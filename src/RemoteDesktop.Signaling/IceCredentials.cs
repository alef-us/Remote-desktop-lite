using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Signaling;

public sealed class IceCredentials
{
    private readonly string[] _stun, _turn;
    private readonly byte[]? _secret;
    private readonly TimeProvider _time;

    public IceCredentials(IConfiguration configuration, TimeProvider time)
    {
        _time = time;
        _stun = ReadUrls(configuration["RDL_STUN_URLS"], false);
        _turn = ReadUrls(configuration["RDL_TURN_URLS"], true);
        if (_stun.Length + _turn.Length > IceConfiguration.MaxServers)
            throw new InvalidOperationException("Configure at most eight ICE server URLs.");
        string? secret = configuration["RDL_TURN_SECRET"];
        if (_turn.Length > 0)
        {
            if (!SignalingProtocol.ValidToken(secret))
                throw new InvalidOperationException("RDL_TURN_SECRET must be a random 64-character hexadecimal shared secret.");
            _secret = Encoding.UTF8.GetBytes(secret!);
        }
        else if (!string.IsNullOrEmpty(secret))
            throw new InvalidOperationException("RDL_TURN_SECRET requires RDL_TURN_URLS.");
        if (_stun.Concat(_turn).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _stun.Length + _turn.Length)
            throw new InvalidOperationException("Duplicate ICE server URLs are not allowed.");
    }

    public IceConfiguration Issue(string roomId, string role)
    {
        var servers = _stun.Select(url => new IceServer(url)).ToList();
        DateTimeOffset? expiry = null;
        if (_turn.Length > 0)
        {
            expiry = DateTimeOffset.FromUnixTimeSeconds((_time.GetUtcNow() + IceConfiguration.CredentialLifetime).ToUnixTimeSeconds());
            string username = expiry.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) +
                ":" + roomId + ":" + role + ":" + Guid.NewGuid().ToString("N");
            // coturn REST authentication signs the username, not "username:realm".
            string password = Convert.ToBase64String(HMACSHA1.HashData(_secret!, Encoding.UTF8.GetBytes(username)));
            servers.AddRange(_turn.Select(url => new IceServer(url, username, password)));
        }
        return new IceConfiguration(servers.ToArray(), expiry);
    }

    private static string[] ReadUrls(string? value, bool turn)
    {
        if (string.IsNullOrEmpty(value)) return [];
        string[] urls = value.Split(';', StringSplitOptions.TrimEntries);
        foreach (string url in urls)
        {
            if (IceServerUrl.IsTurn(url) != turn)
                throw new InvalidOperationException("RDL_STUN_URLS accepts only STUN; RDL_TURN_URLS accepts only TURN.");
        }
        return urls;
    }
}
