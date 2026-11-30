using System.Globalization;
using System.Text.RegularExpressions;

namespace RemoteDesktop.Protocol;

public sealed record IceServer(string Url, string? Username = null, string? Credential = null);

public sealed record IceConfiguration(IceServer[] Servers, DateTimeOffset? ExpiresAt = null)
{
    public static readonly TimeSpan CredentialLifetime = TimeSpan.FromHours(1);
    public const int MaxServers = 8;

    public void Validate(DateTimeOffset now)
    {
        if (Servers is null || Servers.Length > MaxServers)
            throw new InvalidDataException("Invalid ICE server count.");
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasTurn = false;
        foreach (var server in Servers)
        {
            if (server is null) throw new InvalidDataException("Missing ICE server.");
            bool turn = IceServerUrl.IsTurn(server.Url);
            if (!urls.Add(server.Url)) throw new InvalidDataException("Duplicate ICE server.");
            if (turn)
            {
                if (!ValidCredential(server.Username) || !ValidCredential(server.Credential))
                    throw new InvalidDataException("TURN requires bounded, nonempty credentials.");
                hasTurn = true;
            }
            else if (server.Username != null || server.Credential != null)
                throw new InvalidDataException("STUN must not contain credentials.");
        }
        if (hasTurn != ExpiresAt.HasValue || (ExpiresAt is { } expiry &&
            (expiry <= now.AddMinutes(1) || expiry > now + CredentialLifetime + TimeSpan.FromMinutes(5))))
            throw new InvalidDataException("Invalid or expired TURN credential lifetime. Check the system clock.");
    }

    private static bool ValidCredential(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl);
}

public static partial class IceServerUrl
{
    public static bool IsTurn(string? url)
    {
        if (url is null || url.Length > 512) throw new InvalidDataException("Invalid ICE server URL.");
        if (url.StartsWith("turns:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("TURN-over-TLS is disabled: SIPSorcery 10.0.17 does not validate its server certificate.");
        var match = AddressPattern().Match(url);
        if (!match.Success) throw new InvalidDataException("Use stun:host[:port] or turn:host[:port]?transport=udp|tcp.");
        string host = match.Groups["host"].Value.Trim('[', ']');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            (match.Groups["port"].Success && (!int.TryParse(match.Groups["port"].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)))
            throw new InvalidDataException("Invalid ICE server host or port.");
        bool turn = match.Groups["scheme"].Value == "turn";
        if (!turn && match.Groups["transport"].Success)
            throw new InvalidDataException("STUN uses UDP; omit the transport query.");
        return turn;
    }

    [GeneratedRegex(@"\A(?<scheme>stun|turn):(?<host>\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?)(?::(?<port>[0-9]{1,5}))?(?:\?transport=(?<transport>udp|tcp))?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();
}
