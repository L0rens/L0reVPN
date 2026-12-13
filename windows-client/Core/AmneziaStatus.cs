namespace LoreVpn.Core;

public static class AmneziaStatus
{
    public static async Task<bool> ReadHandshakeAsync(TextReader reader, string serverKey, CancellationToken ct)
    {
        var peerKey = Convert.ToHexString(Convert.FromBase64String(serverKey));
        var requestedPeer = false;
        var hasHandshake = false;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
        {
            if (line.StartsWith("public_key=", StringComparison.Ordinal))
                requestedPeer = line.AsSpan("public_key=".Length).Equals(peerKey, StringComparison.OrdinalIgnoreCase);
            else if (requestedPeer && line.StartsWith("last_handshake_time_sec=", StringComparison.Ordinal))
                hasHandshake |= long.TryParse(line.AsSpan("last_handshake_time_sec=".Length), out var seconds) && seconds > 0;
            else if (line.StartsWith("errno=", StringComparison.Ordinal))
            {
                if (line == "errno=0") return hasHandshake;
                break;
            }
        }
        throw new IOException("amneziawg_status_failed");
    }
}
