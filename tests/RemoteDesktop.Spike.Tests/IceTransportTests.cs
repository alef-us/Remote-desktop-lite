using System.Globalization;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using RemoteDesktop.Protocol;
using RemoteDesktop.Signaling;
using RemoteDesktop.Transport;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using IceServer = RemoteDesktop.Protocol.IceServer;

namespace RemoteDesktop.Spike.Tests;

public sealed class IceTransportTests
{
    [Theory]
    [InlineData("turns:relay.example:5349?transport=tcp")]
    [InlineData("turn:relay.example:3478?transport=tls")]
    [InlineData("turn:relay.example:3478?transport=udp&token=secret")]
    [InlineData("turn:user:password@relay.example")]
    [InlineData("turn://relay.example")]
    [InlineData("turn:relay.example:0")]
    [InlineData("turn:relay.example:65536")]
    [InlineData("stun:relay.example?transport=tcp")]
    public void UnsafeOrUnsupportedUrlsAreRejectedInsteadOfSilentlyIgnored(string url)
    {
        Assert.Throws<InvalidDataException>(() => IceServerUrl.IsTurn(url));
    }

    [Fact]
    public void NativeConfigurationPreservesCredentialsAndForbidsRelayWithoutTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var ice = new IceConfiguration([
            new("stun:stun.example:3478"),
            new("turn:[::1]:3478?transport=tcp", "temporary-user", "temporary-password")
        ], now.AddHours(1));
        var native = IceTransport.Configure(ice, true);
        Assert.Equal(RTCIceTransportPolicy.relay, native.iceTransportPolicy);
        Assert.Equal(ice.Servers.Select(server => server.Url), native.iceServers.Select(server => server.urls));
        Assert.Equal("temporary-user", native.iceServers[1].username);
        Assert.Equal("temporary-password", native.iceServers[1].credential);
        Assert.Throws<InvalidDataException>(() => IceTransport.Configure(new IceConfiguration([]), true));
        Assert.Throws<InvalidDataException>(() => (ice with { ExpiresAt = now.AddMinutes(1) }).Validate(now));
        Assert.Throws<InvalidDataException>(() => (ice with { ExpiresAt = null }).Validate(now));
        Assert.Throws<InvalidDataException>(() => (ice with { ExpiresAt = now.AddDays(1) }).Validate(now));
        Assert.Throws<InvalidDataException>(() => new IceConfiguration([ice.Servers[1] with { Credential = "" }],
            ice.ExpiresAt).Validate(now));
        Assert.Throws<InvalidDataException>(() => new IceConfiguration([ice.Servers[1], ice.Servers[1]],
            ice.ExpiresAt).Validate(now));
    }

    [Fact]
    public async Task IceEndpointRequiresExactRoomRoleAndIssuesCoturnRestCredentials()
    {
        string secret = SignalingProtocol.NewToken();
        await using var server = await SignalingServerTests.Server.StartAsync(Settings(secret));
        var ticket = await server.CreateRoomAsync();
        using var missing = await server.Http.GetAsync($"api/rooms/{ticket.RoomId}/host/ice");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var swapped = await GetIceAsync(server, ticket.RoomId, "viewer", ticket.HostToken);
        Assert.Equal(HttpStatusCode.Unauthorized, swapped.StatusCode);
        var other = await server.CreateRoomAsync();
        using var crossRoom = await GetIceAsync(server, other.RoomId, "host", ticket.HostToken);
        Assert.Equal(HttpStatusCode.Unauthorized, crossRoom.StatusCode);
        using var owner = await GetIceAsync(server, ticket.RoomId, "host", server.Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, owner.StatusCode);
        using var response = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        string json = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, json);
        Assert.DoesNotContain(server.Owner, json);
        Assert.DoesNotContain(ticket.HostToken, json);
        var ice = (await response.Content.ReadFromJsonAsync<IceConfiguration>())!;
        ice.Validate(DateTimeOffset.UtcNow);
        Assert.Null(ice.Servers[0].Credential);
        var turn = ice.Servers[1];
        string[] fields = turn.Username!.Split(':');
        Assert.Equal(ticket.RoomId, fields[1]);
        Assert.Equal("host", fields[2]);
        var expiry = DateTimeOffset.FromUnixTimeSeconds(long.Parse(fields[0], CultureInfo.InvariantCulture));
        Assert.Equal(expiry, ice.ExpiresAt);
        Assert.InRange((expiry - DateTimeOffset.UtcNow).TotalSeconds, 3590, 3600);
        string expected = Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(turn.Username)));
        Assert.Equal(expected, turn.Credential);
        using var viewerResponse = await GetIceAsync(server, ticket.RoomId, "viewer", ticket.ViewerToken);
        var viewerIce = (await viewerResponse.Content.ReadFromJsonAsync<IceConfiguration>())!;
        Assert.NotEqual(turn.Username, viewerIce.Servers[1].Username);
        Assert.Contains(":viewer:", viewerIce.Servers[1].Username!);
        using var reissued = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        var fresh = (await reissued.Content.ReadFromJsonAsync<IceConfiguration>())!;
        Assert.NotEqual(turn.Username, fresh.Servers[1].Username);
    }

    [Fact]
    public async Task ExpiredOrRevokedRoomsCannotMintCredentialsAndFetchingDoesNotExtendInvitation()
    {
        var clock = new Clock();
        await using var server = await SignalingServerTests.Server.StartAsync(Settings(SignalingProtocol.NewToken()), clock);
        var ticket = await server.CreateRoomAsync();
        clock.Advance(TimeSpan.FromMinutes(14));
        using var admitted = await GetIceAsync(server, ticket.RoomId, "viewer", ticket.ViewerToken);
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        using var expired = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
        var revoked = await server.CreateRoomAsync();
        using var host = await server.ConnectAsync(revoked, "host");
        using var viewer = await server.ConnectAsync(revoked, "viewer");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        host.Send("disconnect", "");
        Assert.Equal("disconnect", (await viewer.ReceiveAsync(timeout.Token)).Kind);
        using var rejected = await GetIceAsync(server, revoked.RoomId, "viewer", revoked.ViewerToken);
        Assert.Equal(HttpStatusCode.Gone, rejected.StatusCode);
    }

    [Fact]
    public async Task MissingTurnIsExplicitAndIncompleteServerConfigurationFailsStartup()
    {
        await using var server = await SignalingServerTests.Server.StartAsync();
        var ticket = await server.CreateRoomAsync();
        using var response = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        var ice = (await response.Content.ReadFromJsonAsync<IceConfiguration>())!;
        Assert.Empty(ice.Servers);
        Assert.Null(ice.ExpiresAt);
        Assert.Throws<InvalidDataException>(() => IceTransport.Configure(ice, true));
        var invalid = Settings(SignalingProtocol.NewToken());
        invalid.Remove("RDL_TURN_SECRET");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(invalid).Build();
        Assert.Throws<InvalidOperationException>(() => new IceCredentials(configuration, TimeProvider.System));
        invalid["RDL_TURN_URLS"] = "turns:relay.example:5349";
        configuration = new ConfigurationBuilder().AddInMemoryCollection(invalid).Build();
        Assert.Throws<InvalidDataException>(() => new IceCredentials(configuration, TimeProvider.System));
        var native = new InternetSignaling(server.Address);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            native.GetIceAsync(ticket.RoomId, "host", ticket.HostToken, CancellationToken.None));
    }

    [Fact]
    public Task CredentialsAreRenewedAtTheThirtySecondMarginWithoutRevokingTheSession() =>
        TransportIntegrationTests.OnUiThread(async () =>
    {
        var clock = new Clock();
        await using var server = await SignalingServerTests.Server.StartAsync(Settings(SignalingProtocol.NewToken()), clock);
        var ticket = await server.CreateRoomAsync();
        using var response = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        var issued = (await response.Content.ReadFromJsonAsync<IceConfiguration>())!;
        using var hostSignal = await server.ConnectAsync(ticket, "host");
        using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        // A direct pair must also renew provisioned TURN credentials; no external servers are contacted.
        using var host = new PeerLink(hostSignal, true, ice: issued with
        {
            Servers = [new IceServer("turn:127.0.0.1:9", "unused", "unused")]
        }, time: clock);
        using var viewer = new PeerLink(viewerSignal, false);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var hostPump = host.RunAsync(true, connection.Token);
        var viewerPump = viewer.RunAsync(false, connection.Token);
        bool renewed = false;
        try
        {
            await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(timeout.Token);
            Assert.False(host.SelectedPath!.Relayed);
            host.ConfirmActivation();
            await viewer.Authorized.WaitAsync(timeout.Token);
            clock.Advance(issued.ExpiresAt!.Value - clock.GetUtcNow() - TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
            await Task.Delay(1100, timeout.Token);
            Assert.False(hostPump.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            var failure = await Assert.ThrowsAsync<IOException>(() => hostPump.WaitAsync(timeout.Token));
            Assert.Contains("credentials nearing expiry", failure.Message);
            renewed = true;
            using var nextResponse = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
            nextResponse.EnsureSuccessStatusCode();
            var next = (await nextResponse.Content.ReadFromJsonAsync<IceConfiguration>())!;
            Assert.True(next.ExpiresAt > issued.ExpiresAt);
            Assert.NotEqual(issued.Servers[1].Username, next.Servers[1].Username);
        }
        finally
        {
            connection.Cancel();
            try { await Task.WhenAll(hostPump, viewerPump); }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
            catch (IOException) when (renewed) { }
        }
    });

    [Theory]
    [InlineData("udp", ProtocolType.Udp)]
    [InlineData("tcp", ProtocolType.Tcp)]
    public Task ForcedRelayCarriesWssNegotiatedVp8AndDataChannel(string transport, ProtocolType expectedTransport) =>
        TransportIntegrationTests.OnUiThread(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var relay = new TestRelay();
        var settings = Settings(SignalingProtocol.NewToken());
        settings["RDL_STUN_URLS"] = $"stun:127.0.0.1:{relay.Port}";
        settings["RDL_TURN_URLS"] = $"turn:127.0.0.1:{relay.Port}?transport={transport}";
        await using var server = await SignalingServerTests.Server.StartAsync(settings);
        var ticket = await server.CreateRoomAsync();
        using var response = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        var ice = (await response.Content.ReadFromJsonAsync<IceConfiguration>())!;
        relay.Start(ice.Servers[1]);
        using var hostSignal = await server.ConnectAsync(ticket, "host");
        using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
        using var host = new PeerLink(hostSignal, true, ice: ice, relayOnly: true);
        using var viewer = new PeerLink(viewerSignal, false, ice: ice, relayOnly: true);
        host.Peer.RemoteEndpointTranslator = relay.Translate;
        viewer.Peer.RemoteEndpointTranslator = relay.Translate;
        var paths = new List<string>();
        host.PathChanged += path => paths.Add(path.ToString());
        var input = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame = new TaskCompletionSource<(uint Width, uint Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Input += message => input.TrySetResult(message);
        using var encoder = new VpxVideoEncoder();
        using var decoder = new VpxVideoEncoder();
        viewer.Peer.OnVideoFrameReceived += (_, _, bytes, _) =>
        {
            try
            {
                foreach (var sample in decoder.DecodeVideo(bytes, VideoPixelFormatsEnum.Bgr, VpxCodec.Vp8))
                    frame.TrySetResult((sample.Width, sample.Height));
            }
            catch (Exception ex) { frame.TrySetException(ex); }
        };
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var hostPump = host.RunAsync(true, connection.Token);
        var viewerPump = viewer.RunAsync(false, connection.Token);
        try
        {
            await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(timeout.Token);
            Assert.Equal(RTCIceCandidateType.relay, host.SelectedPath!.LocalType);
            Assert.Equal(RTCIceCandidateType.relay, viewer.SelectedPath!.LocalType);
            Assert.Equal(expectedTransport, host.SelectedPath.LocalRelayTransport);
            Assert.Equal(expectedTransport, viewer.SelectedPath.LocalRelayTransport);
            Assert.True(host.SelectedPath.Relayed);
            Assert.Equal(2, relay.AllocationCount);
            Assert.NotEmpty(paths);
            Assert.All(paths, path =>
            {
                Assert.DoesNotContain(ice.Servers[1].Username!, path);
                Assert.DoesNotContain(ice.Servers[1].Credential!, path);
                Assert.DoesNotContain("127.0.0.1", path);
            });
            host.ConfirmActivation();
            await viewer.Authorized.WaitAsync(timeout.Token);
            var command = new ControlMessage("key", Key: 65, Down: true);
            viewer.Send(command);
            Assert.Equal(command, await input.Task.WaitAsync(timeout.Token));
            var pixels = new byte[64 * 48 * 4];
            var encoded = encoder.EncodeVideo(64, 48, pixels, VideoPixelFormatsEnum.Bgra, VpxCodec.Vp8);
            host.Peer.SendVideo(6000, encoded);
            Assert.Equal((64u, 48u), await frame.Task.WaitAsync(timeout.Token));
        }
        finally
        {
            connection.Cancel();
            try { await Task.WhenAll(hostPump, viewerPump); }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
        }
    });

    [Fact]
    public Task RejectedTurnCredentialsCannotFallBackToDirectWithinTheSetupDeadline() =>
        TransportIntegrationTests.OnUiThread(async () =>
    {
        using var relay = new TestRelay();
        var settings = Settings(SignalingProtocol.NewToken());
        settings["RDL_STUN_URLS"] = null;
        settings["RDL_TURN_URLS"] = $"turn:127.0.0.1:{relay.Port}?transport=udp";
        await using var server = await SignalingServerTests.Server.StartAsync(settings);
        var ticket = await server.CreateRoomAsync();
        using var response = await GetIceAsync(server, ticket.RoomId, "host", ticket.HostToken);
        var ice = (await response.Content.ReadFromJsonAsync<IceConfiguration>())!;
        relay.Start(ice.Servers[0]);
        var rejected = ice with { Servers = [ice.Servers[0] with { Credential = "incorrect-password" }] };
        using var hostSignal = await server.ConnectAsync(ticket, "host");
        using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
        using var host = new PeerLink(hostSignal, true, ice: rejected, relayOnly: true);
        using var viewer = new PeerLink(viewerSignal, false, ice: rejected, relayOnly: true);
        var gathered = new ConcurrentBag<RTCIceCandidateType>();
        host.Peer.onicecandidate += candidate => { if (candidate != null) gathered.Add(candidate.type); };
        viewer.Peer.onicecandidate += candidate => { if (candidate != null) gathered.Add(candidate.type); };
        using var connection = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var hostPump = host.RunAsync(true, connection.Token);
        var viewerPump = viewer.RunAsync(false, connection.Token);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(TimeSpan.FromSeconds(20), connection.Token));
            Assert.False(host.Ready.IsCompletedSuccessfully);
            Assert.False(viewer.Ready.IsCompletedSuccessfully);
            Assert.Null(host.SelectedPath);
            Assert.Null(viewer.SelectedPath);
            Assert.Equal(0, relay.AllocationCount);
            Assert.DoesNotContain(RTCIceCandidateType.host, gathered);
            Assert.DoesNotContain(RTCIceCandidateType.srflx, gathered);
        }
        finally
        {
            connection.Cancel();
            try { await Task.WhenAll(hostPump, viewerPump); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    });

    private static Dictionary<string, string?> Settings(string secret) => new()
    {
        ["RDL_STUN_URLS"] = "stun:stun.example:3478",
        ["RDL_TURN_URLS"] = "turn:relay.example:3478?transport=udp",
        ["RDL_TURN_SECRET"] = secret
    };

    private static async Task<HttpResponseMessage> GetIceAsync(SignalingServerTests.Server server, string room,
        string role, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/rooms/{room}/{role}/ice");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await server.Http.SendAsync(request);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _start.AddTicks(_ticks);
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    // The experimental relay is loopback-only test infrastructure, not a production TURN service.
    // Use fixed issued credentials: its REST derivation differs from coturn's username-only HMAC.
#pragma warning disable SIPSORCERY001
    private sealed class TestRelay : IDisposable
    {
        private TurnServer? _server;
        public int Port { get; }
        public int AllocationCount => _server!.Allocations.Count;

        public TestRelay()
        {
            using var reserve = new TcpListener(IPAddress.Loopback, 0);
            reserve.Start();
            Port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        }

        public void Start(IceServer credentials)
        {
            _server = new TurnServer(new TurnServerConfig
            {
                ListenAddress = IPAddress.Loopback,
                Port = Port,
                Username = credentials.Username,
                Password = credentials.Credential,
                Realm = "rdl-test",
                EnableTcp = true,
                EnableUdp = true
            });
            _server.Start();
        }

        public IPEndPoint? Translate(IPEndPoint endpoint) => _server!.TranslateLocalSource(endpoint);
        public void Dispose() => _server?.Dispose();
    }
#pragma warning restore SIPSORCERY001
}
