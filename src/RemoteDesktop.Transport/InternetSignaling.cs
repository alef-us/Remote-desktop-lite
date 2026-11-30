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

    public async Task<RoomTicket> CreateAsync(CancellationToken ct, DeviceRegistration? registration = null)
    {
        string? owner = Environment.GetEnvironmentVariable("RDL_OWNER_TOKEN");
        if (!SignalingProtocol.ValidToken(owner)) throw new InvalidOperationException("Set RDL_OWNER_TOKEN for the host.");
        using var client = new HttpClient { BaseAddress = _server, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        using var response = registration == null ? await client.PostAsync("api/rooms", null, ct) :
            await client.PostAsJsonAsync("api/devices", registration, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Room creation rejected: HTTP {(int)response.StatusCode}.");
        var ticket = await response.Content.ReadFromJsonAsync<RoomTicket>(ct)
            ?? throw new InvalidDataException("Server returned no room ticket.");
        if (!Guid.TryParseExact(ticket.RoomId, "N", out _) || !SignalingProtocol.ValidToken(ticket.HostToken) ||
            !SignalingProtocol.ValidToken(ticket.ViewerToken) || ticket.InvitationExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Server returned an invalid room ticket.");
        return ticket;
    }

    public async Task<ViewerRoute> ResolveAsync(string hostKey, IDeviceSigner viewer, CancellationToken ct)
    {
        string hostId = DeviceAuthentication.Fingerprint(hostKey);
        using var client = new HttpClient { BaseAddress = _server, Timeout = TimeSpan.FromSeconds(10) };
        using var challengeResponse = await client.PostAsJsonAsync($"api/devices/{hostId}/challenge",
            new RoutingRequest(viewer.PublicKey), ct);
        if (!challengeResponse.IsSuccessStatusCode)
            throw new DeviceAuthenticationException($"Trusted host is unavailable or has not admitted this device: HTTP {(int)challengeResponse.StatusCode}.");
        var challenge = await challengeResponse.Content.ReadFromJsonAsync<RoutingChallenge>(ct)
            ?? throw new InvalidDataException("Missing routing challenge.");
        if (!SignalingProtocol.ValidToken(challenge.Nonce)) throw new InvalidDataException("Invalid routing challenge.");
        var proof = new RoutingProof(viewer.PublicKey, challenge.Nonce,
            viewer.Sign(DeviceAuthentication.RoutingTranscript(hostId, viewer.PublicKey, challenge.Nonce)));
        using var response = await client.PostAsJsonAsync($"api/devices/{hostId}/connect", proof, ct);
        if (!response.IsSuccessStatusCode) throw new DeviceAuthenticationException("Trusted-device routing proof was rejected.");
        var route = await response.Content.ReadFromJsonAsync<ViewerRoute>(ct)
            ?? throw new InvalidDataException("Missing trusted-device route.");
        if (!Guid.TryParseExact(route.RoomId, "N", out _) || !SignalingProtocol.ValidToken(route.ViewerToken))
            throw new InvalidDataException("Invalid trusted-device route.");
        return route;
    }
    public async Task<IceConfiguration> GetIceAsync(string roomId, string role, string token, CancellationToken ct)
    {
        if (!Guid.TryParseExact(roomId, "N", out _) || !SignalingProtocol.ValidToken(token) || role is not ("host" or "viewer"))
            throw new ArgumentException("Invalid room credentials for ICE configuration.");
        using var client = new HttpClient { BaseAddress = _server, Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/rooms/{roomId}/{role}/ice");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Gone) throw new RoomExpiredException();
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException($"ICE configuration rejected: HTTP {(int)response.StatusCode}. No direct fallback.");
        await response.Content.LoadIntoBufferAsync(SignalingProtocol.MaxMessageBytes, ct);
        var ice = await response.Content.ReadFromJsonAsync<IceConfiguration>(ct)
            ?? throw new InvalidDataException("Server returned no ICE configuration.");
        ice.Validate(DateTimeOffset.UtcNow);
        return ice;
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
