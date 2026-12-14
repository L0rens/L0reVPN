using System.Diagnostics;
using System.Security.Cryptography;

namespace LoreVpn.App;

/// <summary>
/// Self-update for the Linux client. Uses the same signed manifest format and key as Windows:
/// linux-update.json in the "linux-latest" GitHub release lists the parts of L0reVPN-Linux-x64.tar.gz.
/// The verified package is installed with pkexec (the system asks for the admin password).
/// </summary>
internal sealed class LinuxUpdater
{
    private const string DefaultSource = "https://github.com/L0rens/L0reVPN/releases/download/linux-latest/";
    private const string ManifestName = "linux-update.json";
    private const string PackageFolder = "L0reVPN-Linux-x64";
    private const string InstalledApp = "/opt/lorevpn/LoreVpn";
    private const long PackageLimit = 256L * 1024 * 1024;
    private static readonly Uri Source = new(WindowsUpdater.BuildValue("L0reVpn.LinuxUpdateUrl") is { Length: > 0 } url
        ? url.TrimEnd('/') + "/" : DefaultSource);

    public async Task<WindowsUpdater.Release?> CheckAsync(CancellationToken ct)
    {
        if (!WindowsUpdater.Enabled) return null;
        var manifest = await WindowsUpdater.FetchAsync(WindowsUpdater.Http, ManifestName, 16 * 1024, ct, true, Source)
            .ConfigureAwait(false);
        var release = WindowsUpdater.VerifyRelease(manifest, WindowsUpdater.CurrentVersion, WindowsUpdater.PublicKeyBytes);
        return release is { Size: > PackageLimit } ? throw new InvalidDataException("Update exceeds size limit.") : release;
    }

    /// <summary>Downloads, verifies and unpacks the package; returns the path of its install.sh.</summary>
    public async Task<string> DownloadAsync(WindowsUpdater.Release release, IProgress<int> progress, CancellationToken ct)
    {
        var directory = Path.Combine(Settings.Data, "update", "linux");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var archive = Path.Combine(directory, PackageFolder + ".tar.gz");
        await using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                         64 * 1024, FileOptions.Asynchronous))
        {
            long downloaded = 0;
            foreach (var part in release.Parts)
            {
                var chunk = await WindowsUpdater.FetchAsync(WindowsUpdater.Http, part,
                    (int)Math.Min(int.MaxValue, release.Size - downloaded), ct, false, Source).ConfigureAwait(false);
                await output.WriteAsync(chunk, ct).ConfigureAwait(false);
                downloaded += chunk.Length;
                progress.Report((int)(100 * downloaded / release.Size));
            }
        }
        await using (var input = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read,
                         64 * 1024, FileOptions.Asynchronous))
        {
            if (input.Length != release.Size || !CryptographicOperations.FixedTimeEquals(
                    await SHA256.HashDataAsync(input, ct).ConfigureAwait(false), Convert.FromHexString(release.Sha256)))
            {
                Directory.Delete(directory, true);
                throw new InvalidDataException("Downloaded package does not match the signed release.");
            }
        }
        await RunAsync("tar", ["-xzf", archive, "-C", directory, "--no-same-owner"], ct).ConfigureAwait(false);
        var script = Path.Combine(directory, PackageFolder, "install.sh");
        if (!File.Exists(script)) throw new InvalidDataException("The update package has no install.sh.");
        return script;
    }

    /// <summary>Runs install.sh as root through pkexec. Throws OperationCanceledException if the user declines.</summary>
    public async Task InstallAsync(string script, CancellationToken ct)
    {
        if (!File.Exists("/usr/bin/pkexec")) throw new FileNotFoundException("pkexec");
        var code = await RunAsync("/usr/bin/pkexec", ["/bin/bash", script, Environment.UserName], ct, check: false)
            .ConfigureAwait(false);
        if (code is 126 or 127) throw new OperationCanceledException("The administrator password was not entered.");
        if (code != 0) throw new IOException($"install.sh exited with code {code}.");
    }

    /// <summary>Starts the freshly installed client as soon as this process has exited.</summary>
    public static void RelaunchAfterExit()
    {
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var argument in new[] { "-c", "while kill -0 \"$1\" 2>/dev/null; do sleep 0.3; done; exec \"$2\"",
                     "lorevpn-relaunch", Environment.ProcessId.ToString(), InstalledApp })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
    }

    private static async Task<int> RunAsync(string file, string[] arguments, CancellationToken ct, bool check = true)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"{file} did not start.");
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (check && process.ExitCode != 0)
            throw new IOException($"{Path.GetFileName(file)} failed: {(await errors.ConfigureAwait(false)).Trim()}");
        return process.ExitCode;
    }
}
