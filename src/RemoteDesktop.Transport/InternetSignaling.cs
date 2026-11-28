using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

public sealed class InternetSignaling(Uri server)
{
    private readonly Uri _server = ValidateServer(server.AbsoluteUri);
    public static Uri ValidateServer(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/")
            throw new ArgumentException("Server must be an HTTPS origin, for example https://localhost:7443.");
        return uri;
    }

    public async Task<RoomTicket> CreateAsync(CancellationToken ct)
    {
        string? owner = Environment.GetEnvironmentVariable("RDL_OWNER_TOKEN");
        if (!SignalingProtocol.ValidToken(owner)) throw new InvalidOperationException("Set RDL_OWNER_TOKEN for the host.");
        using var client = new HttpClient { BaseAddress = _server, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        using var response = await client.PostAsync("api/rooms", null, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Room creation rejected: HTTP {(int)response.StatusCode}.");
        var ticket = await response.Content.ReadFromJsonAsync<RoomTicket>(ct)
            ?? throw new InvalidDataException("Server returned no room ticket.");
        if (!Guid.TryParseExact(ticket.RoomId, "N", out _) || !SignalingProtocol.ValidToken(ticket.HostToken) ||
            !SignalingProtocol.ValidToken(ticket.ViewerToken) || ticket.InvitationExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Server returned an invalid room ticket.");
        return ticket;
    }

    public async Task<ISignaling> ConnectAsync(string roomId, string role, string token, CancellationToken ct)
    {
        if (!Guid.TryParseExact(roomId, "N", out _) || !SignalingProtocol.ValidToken(token) || role is not ("host" or "viewer"))
            throw new ArgumentException("Invalid invitation or room credentials.");
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        socket.Options.CollectHttpResponseDetails = true;
        var uri = new UriBuilder(_server) { Scheme = "wss", Path = $"/api/rooms/{roomId}/{role}" }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await socket.ConnectAsync(uri, timeout.Token);
            return new WebSocketSignaling(socket);
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Gone)
        {
            socket.Dispose();
            throw new RoomExpiredException();
        }
        catch (WebSocketException ex) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            socket.Dispose();
            throw new SignalingAuthenticationException(ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class RoomExpiredException() : IOException("Signaling room expired or was revoked; a new invitation is required.");
public sealed class SignalingAuthenticationException(Exception inner)
    : InvalidOperationException("Signaling credentials were rejected.", inner);
