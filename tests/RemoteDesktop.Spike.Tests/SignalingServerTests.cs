using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteDesktop.Protocol;
using RemoteDesktop.Signaling;
using RemoteDesktop.Transport;

namespace RemoteDesktop.Spike.Tests;

public sealed class SignalingServerTests
{
    [Fact]
    public async Task HttpsRequiresOwnerCredentialAndUntrustedCertificatesAreRejected()
    {
        await using var server = await Server.StartAsync();
        using var unauthorized = await server.Http.PostAsync("api/rooms", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var plaintext = new HttpClient();
        using var insecureResponse = await plaintext.GetAsync(new Uri(server.PlainAddress, "health"));
        Assert.Equal(HttpStatusCode.BadRequest, insecureResponse.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/rooms");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", SignalingProtocol.NewToken());
        using var badToken = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, badToken.StatusCode);
        var ticket = await server.CreateRoomAsync();
        Assert.NotEqual(ticket.HostToken, ticket.ViewerToken);
        Assert.InRange((ticket.InvitationExpiresAt - DateTimeOffset.UtcNow).TotalMinutes, 14, 15);
        using var untrusted = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync(new Uri(server.Address, "health")));
        var native = new InternetSignaling(server.Address);
        await Assert.ThrowsAnyAsync<WebSocketException>(() =>
            native.ConnectAsync(ticket.RoomId, "host", ticket.HostToken, CancellationToken.None));
    }

    [Fact]
    public async Task RoleCredentialsCannotBeSwappedAndDuplicateHostIsRejected()
    {
        await using var server = await Server.StartAsync();
        var ticket = await server.CreateRoomAsync();
        using var wrong = server.Socket(ticket.HostToken);
        await Assert.ThrowsAsync<WebSocketException>(() => wrong.ConnectAsync(server.SocketUri(ticket, "viewer"), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.HttpStatusCode);
        using var host = await server.ConnectAsync(ticket, "host");
        using var duplicate = server.Socket(ticket.HostToken);
        await Assert.ThrowsAsync<WebSocketException>(() => duplicate.ConnectAsync(server.SocketUri(ticket, "host"), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.HttpStatusCode);
    }

    [Fact]
    public async Task RoomsAreIsolatedAndProtocolRoleViolationClosesThePair()
    {
        await using var server = await Server.StartAsync();
        var first = await server.CreateRoomAsync();
        var second = await server.CreateRoomAsync();
        using var hostA = await server.ConnectAsync(first, "host");
        using var viewerA = await server.ConnectAsync(first, "viewer");
        using var hostB = await server.ConnectAsync(second, "host");
        using var viewerB = await server.ConnectAsync(second, "viewer");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        hostA.Send("offer", "room-a\r\n");
        hostB.Send("offer", "room-b\r\n");
        Assert.Equal("room-a\r\n", (await viewerA.ReceiveAsync(timeout.Token)).Payload);
        Assert.Equal("room-b\r\n", (await viewerB.ReceiveAsync(timeout.Token)).Payload);
        viewerA.Send("grant", "viewer must not issue permission");
        await Assert.ThrowsAnyAsync<IOException>(() => hostA.ReceiveAsync(timeout.Token));
        hostB.Send("ping", "");
        Assert.Equal("ping", (await viewerB.ReceiveAsync(timeout.Token)).Kind);
    }

    [Fact]
    public Task AuthenticatedWssCarriesWebRtcAndAllowsReconnectAfterSocketLoss() => TransportIntegrationTests.OnUiThread(async () =>
    {
        await using var server = await Server.StartAsync();
        var ticket = await server.CreateRoomAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var hostSignal = await server.ConnectAsync(ticket, "host");
            using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
            using var host = new PeerLink(hostSignal, true);
            using var viewer = new PeerLink(viewerSignal, false);
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var input = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Input += message => input.TrySetResult(message);
            var hostPump = host.RunAsync(true, connection.Token);
            var viewerPump = viewer.RunAsync(false, connection.Token);
            try
            {
                await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(timeout.Token);
                host.ConfirmActivation();
                await viewer.Authorized.WaitAsync(timeout.Token);
                var command = new ControlMessage("key", Key: 65, Down: true);
                viewer.Send(command);
                Assert.Equal(command, await input.Task.WaitAsync(timeout.Token));
                viewerSignal.Dispose();
                await Assert.ThrowsAnyAsync<IOException>(() => hostPump.WaitAsync(timeout.Token));
            }
            finally
            {
                connection.Cancel();
                try { await Task.WhenAll(hostPump, viewerPump); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }
    });

    [Fact]
    public async Task ExplicitDisconnectInvalidatesTheServerInvitation()
    {
        await using var server = await Server.StartAsync();
        var ticket = await server.CreateRoomAsync();
        using var host = await server.ConnectAsync(ticket, "host");
        using var viewer = await server.ConnectAsync(ticket, "viewer");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        host.Send("active", "");
        Assert.Equal("active", (await viewer.ReceiveAsync(timeout.Token)).Kind);
        viewer.Send("disconnect", "");
        try { await host.ReceiveAsync(timeout.Token); }
        catch (IOException) { }
        using var expired = server.Socket(ticket.HostToken);
        await Assert.ThrowsAsync<WebSocketException>(() => expired.ConnectAsync(server.SocketUri(ticket, "host"), timeout.Token));
        Assert.Equal(HttpStatusCode.Gone, expired.HttpStatusCode);
    }

    [Theory]
    [InlineData("http://localhost:7443")]
    [InlineData("https://user:secret@localhost:7443")]
    [InlineData("https://localhost:7443/?token=secret")]
    public void NativeClientsRejectInsecureOrCredentialBearingServerAddresses(string address)
    {
        Assert.Throws<ArgumentException>(() => InternetSignaling.ValidateServer(address));
        Assert.Throws<ArgumentException>(() => new InternetSignaling(new Uri(address)));
    }

    [Fact]
    public async Task HttpRequestRateLimitRejectsTheOneHundredTwentyFirstAttempt()
    {
        await using var server = await Server.StartAsync();
        for (int i = 0; i < 120; i++)
        {
            using var response = await server.Http.PostAsync("api/rooms", null);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var limited = await server.Http.PostAsync("api/rooms", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public void RoomCapacityRejectsTheOneHundredFirstRoom()
    {
        using var rooms = new RoomStore(TimeProvider.System);
        for (int i = 0; i < 100; i++) Assert.NotNull(rooms.Create());
        Assert.Null(rooms.Create());
    }

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan elapsed) => Ticks += elapsed.Ticks;
    }

    [Fact]
    public void InvitationExpiresAtFifteenMinutesAndFailedReconnectDoesNotExtendFiveMinuteDeadline()
    {
        var clock = new Clock();
        var ticket = new RoomTicket(Guid.NewGuid().ToString("N"), SignalingProtocol.NewToken(), SignalingProtocol.NewToken(),
            DateTimeOffset.UtcNow.AddMinutes(15));
        var unused = new SignalingRoom(ticket, clock);
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(unused.Expired);
        var room = new SignalingRoom(ticket, clock);
        Assert.True(room.TryReserve("host", out var pair));
        room.Activate(pair);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(room.Expired);
        room.Detach(pair);
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(room.TryReserve("host", out var failed));
        room.Detach(failed);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(room.Expired);
    }

    internal sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _certificate;
        public string Owner { get; } = SignalingProtocol.NewToken();
        public Uri Address { get; private set; } = null!;
        public Uri PlainAddress { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;

        private Server(IReadOnlyDictionary<string, string?>? configuration, TimeProvider? time)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            // Schannel needs a key container rather than the transient key returned by CreateSelfSigned.
            _certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.DefaultKeySet);
            _app = SignalingApplication.Build([], builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["RDL_OWNER_TOKEN"] = Owner });
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RDL_STUN_URLS"] = null, ["RDL_TURN_URLS"] = null, ["RDL_TURN_SECRET"] = null
                });
                if (configuration != null) builder.Configuration.AddInMemoryCollection(configuration);
                if (time != null) builder.Services.AddSingleton(time);
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(_certificate));
                    options.Listen(IPAddress.Loopback, 0);
                });
            });
        }

        public static async Task<Server> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null,
            TimeProvider? time = null)
        {
            var server = new Server(configuration, time);
            try
            {
                await server._app.StartAsync();
                var addresses = server._app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses;
                server.Address = new Uri(addresses.Single(address => address.StartsWith("https:", StringComparison.Ordinal)));
                server.PlainAddress = new Uri(addresses.Single(address => address.StartsWith("http:", StringComparison.Ordinal)));
                server.Http = new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => server.Trusted(certificate, errors)
                }) { BaseAddress = server.Address, Timeout = TimeSpan.FromSeconds(10) };
                return server;
            }
            catch { await server.DisposeAsync(); throw; }
        }

        private bool Trusted(X509Certificate? certificate, SslPolicyErrors errors) =>
            certificate?.GetCertHashString() == _certificate.Thumbprint &&
            (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;

        public async Task<RoomTicket> CreateRoomAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/rooms");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Owner);
            using var response = await Http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<RoomTicket>() ?? throw new InvalidDataException("Missing room ticket.");
        }

        public ClientWebSocket Socket(string token)
        {
            var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, errors) => Trusted(certificate, errors);
            return socket;
        }

        public Uri SocketUri(RoomTicket ticket, string role) =>
            new UriBuilder(Address) { Scheme = "wss", Path = $"/api/rooms/{ticket.RoomId}/{role}" }.Uri;

        public async Task<WebSocketSignaling> ConnectAsync(RoomTicket ticket, string role)
        {
            var socket = Socket(role == "host" ? ticket.HostToken : ticket.ViewerToken);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await socket.ConnectAsync(SocketUri(ticket, role), timeout.Token);
                return new WebSocketSignaling(socket);
            }
            catch { socket.Dispose(); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(timeout.Token);
            await _app.DisposeAsync();
            Http?.Dispose();
            _certificate.Dispose();
        }
    }
}
