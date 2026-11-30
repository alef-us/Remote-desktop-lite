using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using RemoteDesktop.Protocol;
using RemoteDesktop.Signaling;
using RemoteDesktop.Transport;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Spike.Tests;

public sealed class DeviceIdentityTests
{
    private sealed class Profile : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "rdl-identity-" + Guid.NewGuid().ToString("N"));
        public DeviceIdentity Identity { get; private set; }
        public Profile() => Identity = new DeviceIdentity(Directory);
        public void Reopen() { Identity.Dispose(); Identity = new DeviceIdentity(Directory); }
        public void Dispose()
        {
            Identity.Dispose();
            DeviceIdentity.Reset(Directory);
            System.IO.Directory.Delete(Directory);
        }
    }

    [Fact]
    public void IdentityAndPolicySurviveRestartWithoutPrivateKeyExport()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        string key = host.Identity.PublicKey;
        byte[] transcript = DeviceAuthentication.Transcript("persistence-test", SignalingProtocol.NewToken());
        host.Identity.Pair(viewer.Identity.PublicKey, "Viewer");
        var bounds = new Rectangle(-1920, 0, 1920, 1080);
        host.Identity.SetAutomatic(viewer.Identity.PublicKey, bounds, "DISPLAY_TEST");
        host.Reopen();
        Assert.Equal(key, host.Identity.PublicKey);
        DeviceAuthentication.Verify(key, transcript, host.Identity.Sign(transcript));
        Assert.Equal(bounds, host.Identity.Find(viewer.Identity.PublicKey)!.Automatic!.Bounds);
        string stored = File.ReadAllText(Path.Combine(host.Directory, "identity.json"));
        Assert.DoesNotContain("Private", stored, StringComparison.OrdinalIgnoreCase);
        using var cng = CngKey.Open("RemoteDesktopLite.v1." + Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(host.Directory.ToUpperInvariant()))), CngProvider.MicrosoftSoftwareKeyStorageProvider);
        Assert.Throws<CryptographicException>(() => cng.Export(CngKeyBlobFormat.EccPrivateBlob));
    }

    [Fact]
    public void LostCorruptOrConcurrentlyChangedStoreFailsClosedUntilExplicitReset()
    {
        using var profile = new Profile();
        string original = profile.Identity.PublicKey;
        string file = Path.Combine(profile.Directory, "identity.json");
        File.WriteAllText(file, "{}");
        Assert.Throws<InvalidDataException>(() => profile.Identity.EnsureCurrent());
        profile.Identity.Dispose();
        Assert.Throws<InvalidDataException>(() => new DeviceIdentity(profile.Directory));
        File.Delete(file);
        Assert.Throws<InvalidDataException>(() => new DeviceIdentity(profile.Directory));
        DeviceIdentity.Reset(profile.Directory);
        profile.Reopen();
        Assert.NotEqual(original, profile.Identity.PublicKey);
        using var another = new DeviceIdentity(profile.Directory);
        using var peer = new Profile();
        profile.Identity.Pair(peer.Identity.PublicKey, "Peer");
        Assert.Throws<InvalidDataException>(() => another.Pair(peer.Identity.PublicKey, "Peer"));
    }

    [Fact]
    public void DisableAndForgetPersistAndIncompletePairingCannotEnableAutomaticAccess()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        string key = viewer.Identity.PublicKey;
        host.Identity.Pair(key, "Viewer", confirmed: false);
        Assert.Throws<InvalidOperationException>(() => host.Identity.SetAutomatic(key, new Rectangle(0, 0, 64, 48), "DISPLAY_TEST"));
        host.Identity.ConfirmPair(key);
        host.Identity.SetAutomatic(key, new Rectangle(0, 0, 64, 48), "DISPLAY_TEST");
        var permission = new SessionPermission(new Rectangle(0, 0, 64, 48), deviceId: viewer.Identity.Id);
        var credentials = permission.Grant.Credentials;
        Assert.False(permission.CanResume(credentials, host.Identity.Id));
        Assert.True(permission.CanResume(credentials, viewer.Identity.Id));
        permission.Revoke();
        Assert.False(permission.CanResume(credentials, viewer.Identity.Id));
        Assert.NotNull(host.Identity.Find(key)!.Automatic);
        host.Identity.SetAutomatic(key, null);
        host.Reopen();
        Assert.Null(host.Identity.Find(key)!.Automatic);
        host.Identity.Forget(key);
        host.Reopen();
        Assert.Null(host.Identity.Find(key));
    }

    [Fact]
    public void ProofBindsFreshChallengesRolesIdentityPermissionsAndDescriptions()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        var hello = new DeviceHello(1, viewer.Identity.PublicKey, "Viewer", SignalingProtocol.NewToken(), false, "",
            Convert.ToHexString(SHA256.HashData([])), true);
        var challenge = new DeviceChallenge(host.Identity.PublicKey, "Host", SignalingProtocol.NewToken());
        byte[] proof = DeviceAuthentication.Introduction(hello, challenge, "viewer-proof");
        string signed = viewer.Identity.Sign(proof);
        foreach (byte[] altered in new[]
        {
            DeviceAuthentication.Introduction(hello, challenge with { Nonce = SignalingProtocol.NewToken() }, "viewer-proof"),
            DeviceAuthentication.Introduction(hello with { Automatic = false }, challenge, "viewer-proof"),
            DeviceAuthentication.Introduction(hello with { Pair = true }, challenge, "viewer-proof"),
            DeviceAuthentication.Introduction(hello, challenge, "host-proof"),
            DeviceAuthentication.Introduction(hello with { SessionId = Guid.NewGuid().ToString("N") }, challenge, "viewer-proof")
        })
            Assert.Throws<DeviceAuthenticationException>(() => DeviceAuthentication.Verify(viewer.Identity.PublicKey, altered, signed));
        Assert.Throws<DeviceAuthenticationException>(() => DeviceAuthentication.Verify(host.Identity.PublicKey, proof, signed));
        var sender = new ConnectionAuthentication(host.Identity, hello, challenge, true);
        var receiver = new ConnectionAuthentication(viewer.Identity, hello, challenge, false);
        var offer = sender.SignDescription("offer-with-dtls-fingerprint", "", "grant");
        Assert.Equal(offer.Description, receiver.VerifyDescription(offer, "", "grant"));
        Assert.Throws<DeviceAuthenticationException>(() => receiver.VerifyDescription(offer with { Description = "substituted" }, "", "grant"));
        Assert.Throws<DeviceAuthenticationException>(() => receiver.VerifyDescription(offer, "", "different-grant"));
        var answer = receiver.SignDescription("answer-with-dtls-fingerprint", offer.Description, "grant");
        Assert.Throws<DeviceAuthenticationException>(() => sender.VerifyDescription(answer, "other-offer", "grant"));
        string activation = sender.SignActivation(offer.Description, answer.Description, "grant");
        receiver.VerifyActivation(activation, offer.Description, answer.Description, "grant");
        Assert.Throws<DeviceAuthenticationException>(() => receiver.VerifyActivation(activation, offer.Description, "other-answer", "grant"));
    }

    [Fact]
    public Task MutualPairingAndFreshResumeOverWssDeliverSignedWebRtcVideoAndInput() =>
        TransportIntegrationTests.OnUiThread(async () =>
    {
        using var hostProfile = new Profile();
        using var viewerProfile = new Profile();
        await using var server = await SignalingServerTests.Server.StartAsync();
        var ticket = await server.CreateRoomAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        SessionPermission? permission = null;
        SessionCredentials credentials = new("", "");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var hostSignal = await server.ConnectAsync(ticket, "host");
            using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
            bool hostConfirmed = false, viewerConfirmed = false;
            async Task<AuthenticatedRequest> Accept()
            {
                var initial = await hostSignal.ReceiveAsync(timeout.Token);
                return await DeviceSession.AcceptAsync(hostSignal, initial, hostProfile.Identity,
                    (key, _) => hostConfirmed = key == viewerProfile.Identity.PublicKey, timeout.Token);
            }
            var accepted = Accept();
            var connected = DeviceSession.ConnectAsync(viewerSignal, viewerProfile.Identity, credentials, attempt == 0,
                attempt == 0 ? null : hostProfile.Identity.PublicKey,
                (key, _) => viewerConfirmed = key == hostProfile.Identity.PublicKey, timeout.Token, automatic: attempt != 0);
            var hostAuth = await accepted;
            var viewerAuth = await connected;
            Assert.True(hostAuth.Paired);
            if (attempt == 0)
            {
                Assert.True(hostConfirmed && viewerConfirmed);
                permission = new SessionPermission(new Rectangle(0, 0, 64, 48), deviceId: viewerProfile.Identity.Id);
            }
            else
            {
                Assert.False(hostConfirmed || viewerConfirmed);
                Assert.True(permission!.CanResume(hostAuth.Credentials, hostAuth.Authentication.PeerId));
            }
            string grant = JsonSerializer.Serialize(permission!.Grant);
            hostSignal.Send("grant", grant);
            Assert.Equal(grant, (await viewerSignal.ReceiveAsync(timeout.Token)).Payload);
            credentials = permission.Grant.Credentials;
            using var host = new PeerLink(hostSignal, true, hostAuth.Authentication, grant);
            using var viewer = new PeerLink(viewerSignal, false, viewerAuth, grant);
            using var encoder = new VpxVideoEncoder();
            using var decoder = new VpxVideoEncoder();
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var input = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new TaskCompletionSource<(uint, uint)>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Input += command => input.TrySetResult(command);
            viewer.Peer.OnVideoFrameReceived += (_, _, bytes, _) =>
            {
                try
                {
                    foreach (var sample in decoder.DecodeVideo(bytes, VideoPixelFormatsEnum.Bgr, VpxCodec.Vp8))
                        frame.TrySetResult((sample.Width, sample.Height));
                }
                catch (Exception ex) { frame.TrySetException(ex); }
            };
            var hostPump = host.RunAsync(true, connection.Token);
            var viewerPump = viewer.RunAsync(false, connection.Token);
            try
            {
                await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(timeout.Token);
                Assert.False(viewer.Authorized.IsCompleted);
                Assert.True(permission.Activate(credentials));
                host.ConfirmActivation();
                await viewer.Authorized.WaitAsync(timeout.Token);
                var command = new ControlMessage("key", Key: 65, Down: true);
                viewer.Send(command);
                Assert.Equal(command, await input.Task.WaitAsync(timeout.Token));
                byte[] pixels = new byte[64 * 48 * 4];
                for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 220; pixels[i + 3] = 255; }
                host.Peer.SendVideo(6000, encoder.EncodeVideo(64, 48, pixels, VideoPixelFormatsEnum.Bgra, VpxCodec.Vp8));
                Assert.Equal((64u, 48u), await frame.Task.WaitAsync(timeout.Token));
                if (attempt == 0) viewerSignal.Dispose(); else viewer.Disconnect();
                await Assert.ThrowsAnyAsync<IOException>(() => hostPump.WaitAsync(timeout.Token));
            }
            finally
            {
                permission.Suspend();
                connection.Cancel();
                try { await Task.WhenAll(hostPump, viewerPump); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }
        hostProfile.Reopen(); viewerProfile.Reopen();
        Assert.True(hostProfile.Identity.Find(viewerProfile.Identity.PublicKey)!.Confirmed);
        Assert.True(viewerProfile.Identity.Find(hostProfile.Identity.PublicKey)!.Confirmed);
    });

    [Fact]
    public async Task PairingDenialAndChangedHostKeyDoNotCreateTrust()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        using var wrong = new Profile();
        await using var server = await SignalingServerTests.Server.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ticket = await server.CreateRoomAsync();
            using var hostSignal = await server.ConnectAsync(ticket, "host");
            using var viewerSignal = await server.ConnectAsync(ticket, "viewer");
            var client = DeviceSession.ConnectAsync(viewerSignal, viewer.Identity, new("", ""), true,
                attempt == 0 ? wrong.Identity.PublicKey : null, (_, _) => false, timeout.Token);
            var initial = await hostSignal.ReceiveAsync(timeout.Token);
            var accept = DeviceSession.AcceptAsync(hostSignal, initial, host.Identity, (_, _) => true, timeout.Token);
            await Assert.ThrowsAsync<DeviceAuthenticationException>(() => client);
            viewerSignal.Dispose();
            await Assert.ThrowsAnyAsync<IOException>(() => accept);
            Assert.Empty(host.Identity.Peers);
            Assert.Empty(viewer.Identity.Peers);
        }
    }

    [Fact]
    public async Task StableRoutingRequiresOwnerRegistrationAdmittedKeyAndOneUseProof()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        using var stranger = new Profile();
        await using var server = await SignalingServerTests.Server.StartAsync();
        var registration = new DeviceRegistration(host.Identity.PublicKey, [viewer.Identity.PublicKey]);
        using (var rejected = await server.Http.PostAsJsonAsync("api/devices", registration))
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        async Task<RoomTicket> Register(DeviceRegistration body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/devices")
            {
                Content = JsonContent.Create(body)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.Owner);
            using var response = await server.Http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<RoomTicket>())!;
        }
        var ticket = await Register(registration);
        string path = "api/devices/" + host.Identity.Id;
        using (var rejected = await server.Http.PostAsJsonAsync(path + "/challenge", new RoutingRequest(stranger.Identity.PublicKey)))
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        async Task<RoutingChallenge> Challenge()
        {
            using var response = await server.Http.PostAsJsonAsync(path + "/challenge", new RoutingRequest(viewer.Identity.PublicKey));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<RoutingChallenge>())!;
        }
        var wrong = await Challenge();
        var forged = new RoutingProof(viewer.Identity.PublicKey, wrong.Nonce,
            stranger.Identity.Sign(DeviceAuthentication.RoutingTranscript(host.Identity.Id, viewer.Identity.PublicKey, wrong.Nonce)));
        using (var rejected = await server.Http.PostAsJsonAsync(path + "/connect", forged))
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        var challenge = await Challenge();
        var proof = new RoutingProof(viewer.Identity.PublicKey, challenge.Nonce,
            viewer.Identity.Sign(DeviceAuthentication.RoutingTranscript(host.Identity.Id, viewer.Identity.PublicKey, challenge.Nonce)));
        using (var response = await server.Http.PostAsJsonAsync(path + "/connect", proof))
        {
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("HostToken", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(server.Owner, json);
            var route = JsonSerializer.Deserialize<ViewerRoute>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(ticket.RoomId, route.RoomId);
            Assert.Equal(ticket.ViewerToken, route.ViewerToken);
        }
        using (var replay = await server.Http.PostAsJsonAsync(path + "/connect", proof))
            Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
        await Register(registration with { ViewerKeys = [] });
        using var removed = await server.Http.PostAsJsonAsync(path + "/challenge", new RoutingRequest(viewer.Identity.PublicKey));
        Assert.Equal(HttpStatusCode.Forbidden, removed.StatusCode);
    }

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void RoutingChallengeExpiresAtTwoMinutesAndReplacementKeepsStableIdentity()
    {
        using var host = new Profile();
        using var viewer = new Profile();
        var clock = new Clock();
        using var rooms = new RoomStore(clock);
        var routes = new DeviceRoutes(rooms, clock);
        var registration = new DeviceRegistration(host.Identity.PublicKey, [viewer.Identity.PublicKey]);
        var first = routes.Register(registration)!;
        var challenge = routes.ChallengeFor(host.Identity.Id, viewer.Identity.PublicKey)!;
        var proof = new RoutingProof(viewer.Identity.PublicKey, challenge.Nonce,
            viewer.Identity.Sign(DeviceAuthentication.RoutingTranscript(host.Identity.Id, viewer.Identity.PublicKey, challenge.Nonce)));
        clock.Ticks += DeviceRoutes.ChallengeLifetime.Ticks;
        Assert.Null(routes.Resolve(host.Identity.Id, proof));
        var second = routes.Register(registration)!;
        Assert.NotEqual(first.RoomId, second.RoomId);
        Assert.Null(rooms.Find(first.RoomId));
        Assert.NotNull(routes.ChallengeFor(host.Identity.Id, viewer.Identity.PublicKey));
    }

    [Fact]
    public Task HostAutomaticAccessRequiresOptInAndDisconnectDoesNotEraseTheGrant() =>
        TransportIntegrationTests.OnUiThread(async () =>
    {
        using var hostProfile = new Profile();
        using var viewer = new Profile();
        var display = RemoteDesktop.Spike.UI.MonitorInfo.List().First();
        var monitor = display.CurrentBounds!.Value;
        hostProfile.Identity.Pair(viewer.Identity.PublicKey, "Viewer");
        hostProfile.Identity.SetAutomatic(viewer.Identity.PublicKey, monitor, "different-display");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var host = new HostApp(IPAddress.Loopback, port, 5, 0, identityDirectory: hostProfile.Directory)
            { Opacity = 0, ShowInTaskbar = false };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.FormClosed += (_, _) => closed.TrySetResult();
        int prompts = 0;
        bool approve = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            nint dialog = FindWindow(null, "Remote access request");
            if (dialog == 0) return;
            GetWindowThreadProcessId(dialog, out uint process);
            if (process != Environment.ProcessId) return;
            if (approve)
            {
                prompts++;
                SendMessage(GetDlgItem(dialog, 6), 0x00F5, 0, 0);
            }
        };
        timer.Start();
        host.Show();
        try
        {
            void ChangeTrust(string action)
            {
                using var click = new System.Windows.Forms.Timer { Interval = 50 };
                click.Tick += (_, _) =>
                {
                    var dialog = System.Windows.Forms.Application.OpenForms.Cast<System.Windows.Forms.Form>()
                        .SingleOrDefault(form => form.Text == "Trusted devices");
                    if (dialog == null) return;
                    click.Stop();
                    dialog.Controls.OfType<System.Windows.Forms.ListBox>().Single().SelectedIndex = 0;
                    if (action is "Forget device" or "Enable automatic")
                    {
                        using var yes = new System.Windows.Forms.Timer { Interval = 50 };
                        yes.Tick += (_, _) =>
                        {
                            nint confirm = FindWindow(null, action == "Forget device" ? "Forget device" : "Enable automatic access");
                            GetWindowThreadProcessId(confirm, out uint process);
                            if (confirm != 0 && process == Environment.ProcessId)
                                SendMessage(GetDlgItem(confirm, 6), 0x00F5, 0, 0);
                        };
                        yes.Start();
                        dialog.Controls.OfType<System.Windows.Forms.Button>().Single(button => button.Text == action).PerformClick();
                    }
                    else dialog.Controls.OfType<System.Windows.Forms.Button>().Single(button => button.Text == action).PerformClick();
                    dialog.Close();
                };
                click.Start();
                host.Controls.OfType<System.Windows.Forms.FlowLayoutPanel>().Single().Controls
                    .OfType<System.Windows.Forms.Button>().Single(button => button.Text == "Trusted devices").PerformClick();
            }
            for (int attempt = 0; attempt < 5; attempt++)
            {
                using var signal = await TcpSignaling.ConnectAsync("127.0.0.1", port, timeout.Token);
                approve = attempt is 0 or 1 or 3 or 4;
                var auth = await DeviceSession.ConnectAsync(signal, viewer.Identity, new("", ""), false,
                    hostProfile.Identity.PublicKey, (_, _) => false, timeout.Token, automatic: attempt != 1);
                var response = await signal.ReceiveAsync(timeout.Token);
                Assert.Equal("grant", response.Kind);
                using var peer = new PeerLink(signal, false, auth, response.Payload);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pump = peer.RunAsync(false, connection.Token);
                try
                {
                    await Task.WhenAll(peer.Ready, peer.Authorized).WaitAsync(timeout.Token);
                    if (attempt == 0)
                    {
                        ChangeTrust("Enable automatic");
                        host.Controls.OfType<System.Windows.Forms.FlowLayoutPanel>().Single().Controls
                            .OfType<System.Windows.Forms.Button>().Single(button => button.Text == "Disconnect session").PerformClick();
                    }
                    else if (attempt == 2) ChangeTrust("Disable automatic");
                    else if (attempt == 3) ChangeTrust("Forget device");
                    else peer.Disconnect();
                    await Assert.ThrowsAnyAsync<IOException>(() => pump.WaitAsync(timeout.Token));
                }
                finally
                {
                    connection.Cancel();
                    try { await pump; }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                }
            }
            Assert.Equal(4, prompts);
            hostProfile.Reopen();
            Assert.Null(hostProfile.Identity.Find(viewer.Identity.PublicKey));
        }
        finally { host.Close(); await closed.Task.WaitAsync(timeout.Token); }
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string windowName);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
