using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LoreVpn.Core;

namespace LoreVpn.App;

internal sealed class LinuxSecrets : ISecretStore
{
    private readonly Dictionary<string, string> session = [];

    public string? Get(string name)
    {
        return session.GetValueOrDefault(name) ?? SecretTool("lookup", name);
    }

    public void Set(string name, string? value)
    {
        if (value is null)
        {
            session.Remove(name);
            SecretTool("clear", name);
        }
        else
        {
            session[name] = value;
            SecretTool("store", name, value);
        }
    }

    private static string? SecretTool(string action, string id, string? value = null)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/secret-tool")) return null;
        var startInfo = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(action);
        if (action == "store")
        {
            startInfo.ArgumentList.Add("--label");
            startInfo.ArgumentList.Add("L0reVPN");
        }
        startInfo.ArgumentList.Add("application");
        startInfo.ArgumentList.Add("lorevpn");
        startInfo.ArgumentList.Add("credential");
        startInfo.ArgumentList.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (value is not null) process.StandardInput.Write(value);
            process.StandardInput.Close();
            if (!process.WaitForExit(2000))
            {
                process.Kill(true);
                return null;
            }
            errors.GetAwaiter().GetResult();
            var result = output.GetAwaiter().GetResult().TrimEnd('\n', '\r');
            return process.ExitCode == 0 && result.Length != 0 ? result : null;
        }
        catch (Exception problem) when (problem is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
