using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using RemoteDesktop.Transport;
using RemoteDesktop.Protocol;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Spike.Tests;

public sealed class TransportIntegrationTests
{
    [Fact]
    public async Task SignalingPreservesPayloadAndRejectsOversizedFrames()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
            using var serverSocket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var server = new TcpSignaling(serverSocket);
            using var signaling = new TcpSignaling(client);
            const string sdp = "v=0\r\nm=video|unchanged\r\n";
            signaling.Send("offer", sdp);
            Assert.Equal(new SignalMessage("offer", sdp), await server.ReceiveAsync(timeout.Token));
            Assert.Throws<InvalidDataException>(() => signaling.Send("offer", new string('x', 65536)));
            await client.GetStream().WriteAsync(new byte[] { 0, 1, 0, 1 }, timeout.Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => server.ReceiveAsync(timeout.Token));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public Task WebRtcDeliversVp8AndControlAndDetectsSocketLoss() => OnUiThread(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
            using var serverSocket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var hostSignal = new TcpSignaling(serverSocket);
            using var viewerSignal = new TcpSignaling(client);
            using var host = new PeerLink(hostSignal, true);
            using var viewer = new PeerLink(viewerSignal, false);
            using var encoder = new VpxVideoEncoder();
            using var decoder = new VpxVideoEncoder();
            var inputReceived = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decoded = new TaskCompletionSource<(uint Width, uint Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Input += message => inputReceived.TrySetResult(message);
            viewer.Peer.OnVideoFrameReceived += (_, _, bytes, _) =>
            {
                try
                {
                    foreach (var sample in decoder.DecodeVideo(bytes, VideoPixelFormatsEnum.Bgr, VpxCodec.Vp8))
                        decoded.TrySetResult((sample.Width, sample.Height));
                }
                catch (Exception ex) { decoded.TrySetException(ex); }
            };
            var hostPump = host.RunAsync(true, timeout.Token);
            var viewerPump = viewer.RunAsync(false, timeout.Token);
            try
            {
                await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(timeout.Token);
                Assert.False(viewer.Authorized.IsCompleted);
                host.ConfirmActivation();
                await viewer.Authorized.WaitAsync(timeout.Token);
                var command = new ControlMessage("key", Key: 16, Down: true);
                viewer.Send(command);
                Assert.Equal(command, await inputReceived.Task.WaitAsync(timeout.Token));
                byte[] pixels = new byte[64 * 48 * 4];
                for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 220; pixels[i + 3] = 255; }
                var encoded = encoder.EncodeVideo(64, 48, pixels, VideoPixelFormatsEnum.Bgra, VpxCodec.Vp8);
                Assert.NotEmpty(encoded);
                host.Peer.SendVideo(6000, encoded);
                Assert.Equal((64u, 48u), await decoded.Task.WaitAsync(timeout.Token));
                client.Dispose();
                await Assert.ThrowsAnyAsync<IOException>(() => hostPump.WaitAsync(timeout.Token));
            }
            finally
            {
                timeout.Cancel();
                try { await Task.WhenAll(hostPump, viewerPump); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { }
            }
        }
        finally { listener.Stop(); }
    });

    [Fact]
    public Task HostRequiresConsentResumesSameSessionAndRejectsRevokedSecret() => OnUiThread(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        using var host = new HostApp(IPAddress.Loopback, port, 5, 0) { ShowInTaskbar = false, Opacity = 0 };
        var hostClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.FormClosed += (_, _) => hostClosed.TrySetResult();
        using var clickTimer = new System.Windows.Forms.Timer { Interval = 50 };
        var dialogSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool approve = false;
        clickTimer.Tick += (_, _) =>
        {
            nint dialog = FindWindow(null, "Remote access request");
            if (dialog == 0) return;
            GetWindowThreadProcessId(dialog, out uint process);
            if (process != Environment.ProcessId) return;
            dialogSeen.TrySetResult();
            if (approve) SendMessage(GetDlgItem(dialog, 6), 0x00F5, 0, 0);
        };
        clickTimer.Start();
        host.Show();
        try
        {
            SessionCredentials credentials;
            using (var signal = await TcpSignaling.ConnectAsync("127.0.0.1", port, timeout.Token))
            {
                signal.Send("hello", JsonSerializer.Serialize(new SessionCredentials("", "")));
                var response = signal.ReceiveAsync(timeout.Token);
                await dialogSeen.Task.WaitAsync(timeout.Token);
                Assert.False(response.IsCompleted);
                approve = true;
                var grant = await response;
                Assert.Equal("grant", grant.Kind);
                credentials = JsonSerializer.Deserialize<SessionGrant>(grant.Payload)!.Credentials;
                using var peer = new PeerLink(signal, false);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pump = peer.RunAsync(false, connection.Token);
                try
                {
                    await Task.WhenAll(peer.Ready, peer.Authorized).WaitAsync(timeout.Token);
                    signal.Dispose();
                    await Assert.ThrowsAnyAsync<IOException>(() => pump.WaitAsync(timeout.Token));
                }
                finally
                {
                    connection.Cancel();
                    try { await pump; }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                }
            }
            using (var resumed = await TcpSignaling.ConnectAsync("127.0.0.1", port, timeout.Token))
            {
                resumed.Send("hello", JsonSerializer.Serialize(credentials));
                var grant = await resumed.ReceiveAsync(timeout.Token);
                Assert.Equal("grant", grant.Kind);
                Assert.Equal(credentials, JsonSerializer.Deserialize<SessionGrant>(grant.Payload)!.Credentials);
                using var peer = new PeerLink(resumed, false);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pump = peer.RunAsync(false, connection.Token);
                try
                {
                    await Task.WhenAll(peer.Ready, peer.Authorized).WaitAsync(timeout.Token);
                    peer.Disconnect();
                    await Assert.ThrowsAnyAsync<IOException>(() => pump.WaitAsync(timeout.Token));
                }
                finally
                {
                    connection.Cancel();
                    try { await pump; }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                }
            }
            using var rejected = await TcpSignaling.ConnectAsync("127.0.0.1", port, timeout.Token);
            rejected.Send("hello", JsonSerializer.Serialize(credentials));
            Assert.Equal("denied", (await rejected.ReceiveAsync(timeout.Token)).Kind);
        }
        finally
        {
            host.Close();
            await hostClosed.Task.WaitAsync(timeout.Token);
        }
    });

    [Fact]
    public Task ViewerForwardsKeysOnlyFromFocusedImage() => OnUiThread(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new ViewerApp("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
            { ShowInTaskbar = false, Opacity = 0 };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.FormClosed += (_, _) => closed.TrySetResult();
        viewer.Show();
        try
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var signal = new TcpSignaling(socket);
            Assert.Equal("hello", (await signal.ReceiveAsync(timeout.Token)).Kind);
            var permission = new SessionPermission(new System.Drawing.Rectangle(0, 0, 64, 48));
            signal.Send("grant", JsonSerializer.Serialize(permission.Grant));
            using var peer = new PeerLink(signal, true);
            var received = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.Input += message => { if (message.Kind == "key") received.TrySetResult(message); };
            var pump = peer.RunAsync(true, timeout.Token);
            try
            {
                await peer.Ready.WaitAsync(timeout.Token);
                peer.ConfirmActivation();
                while (!viewer.Controls.OfType<Label>().Single(label => label.Name == "ConnectionStatus")
                    .Text.StartsWith("CONNECTED:", StringComparison.Ordinal))
                    await Task.Delay(20, timeout.Token);
                var onKeyDown = typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                viewer.Controls.OfType<Button>().Single().Focus();
                onKeyDown.Invoke(viewer, [new KeyEventArgs(Keys.B)]);
                Assert.False(received.Task.IsCompleted);
                viewer.Activate();
                Assert.True(viewer.Controls.OfType<PictureBox>().Single().Focus());
                onKeyDown.Invoke(viewer, [new KeyEventArgs(Keys.A)]);
                Assert.Equal(new ControlMessage("key", Key: (int)Keys.A, Down: true),
                    await received.Task.WaitAsync(timeout.Token));
            }
            finally
            {
                viewer.Close();
                await closed.Task.WaitAsync(timeout.Token);
                timeout.Cancel();
                try { await pump; }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }
        finally { listener.Stop(); }
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string windowName);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    internal static Task OnUiThread(Func<Task> test)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var form = new Form { ShowInTaskbar = false, Opacity = 0 };
            form.Shown += async (_, _) =>
            {
                try { await test(); result.TrySetResult(); }
                catch (Exception ex) { result.TrySetException(ex); }
                finally { form.Close(); }
            };
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }
}
