# Remote Desktop Lite

A personal remote-access tool for Windows 11. Documents: [specification](SPECIFICATION.md), [roadmap](ROADMAP.md) (including the Phase 1 technical-debt list).

## Phase 1 — local spike: screen capture and input

Project [src/RemoteDesktop.Spike](src/RemoteDesktop.Spike): a local check of Windows Graphics Capture
and SendInput with no network, WebRTC, services or pairing. Run results are in [reports/](reports).

Requirements: Windows 11, .NET 10 SDK.

```powershell
dotnet build src\RemoteDesktop.Spike
dotnet run --project src\RemoteDesktop.Spike
dotnet test tests\RemoteDesktop.Spike.Tests
```

### Usage

1. Select a monitor and click **Start capture** — the window shows a live image of that monitor.
   The preview is non-interactive to avoid an input → capture feedback loop.
2. Synthetic input is **disabled by default**. The **Allow synthetic input** button is a local user
   permission; clicking it again, locking Windows, or a session disconnect revokes it and releases every
   key/button the app is holding. After a lock the permission does not come back by itself.
3. **Input self-test** sends input only to its own test window (plus a cursor-position check at the monitor
   edges and centre), then restores the cursor. Do not touch the mouse or keyboard while it runs.

Automatic run (moves the cursor and drives the test window; needs an interactive desktop):

```powershell
RemoteDesktop.Spike.exe --auto --soak 600 --cycles 10 --report reports\run.md
```

Exit code `0` means no FAIL, `1` means at least one FAIL. "Not run" rows must be closed manually.

### Layout

| Folder | Purpose |
|---|---|
| `Capture/` | WinRT/D3D interop, `MonitorCapture` (WGC), `FrameMailbox` — a single "latest frame wins" slot, no queue growth |
| `Input/` | `InputGate` (permission), `InputInjector` (SendInput + held-key tracking), `CoordinateMapper` (viewer → pixel → 0..65535) |
| `Diagnostics/` | FPS, frame age before preview paint, CPU, memory |
| `UI/` | Main window, preview, input test window, self-test, report |

### Limitations

- Metrics are local: "frame age" is arrival in the app to paint, not remote-session latency. GPU is not measured.
- Windows Graphics Capture delivers frames only when the screen changes; a static desktop yields few frames.
  Use the "Animation (load)" toggle for load measurements.
- SendInput does not work over higher-integrity windows (UIPI), the lock screen, UAC or the Secure Desktop;
  bypassing this is out of scope. A send failure is returned as `InjectResult.Failed`.
- The yellow Windows capture border cannot be disabled (needs a newer SDK contract).
- Not automated: DPI/resolution changes, multiple monitors, Windows lock, UAC.

## Phase 3 - attended access over an isolated LAN

The [transport project](src/RemoteDesktop.Transport) now includes host approval, native viewer control
over an ordered WebRTC DataChannel, visible status, revocation and five-minute network-loss resumption.
It replaces the original viewing-only loopback entry points.

**Prototype limitation:** TCP signaling is plaintext and device identity is not verified. WebRTC still
encrypts video and input, but an attacker able to intercept signaling can steal session credentials or
substitute a connection. Use only on an isolated, trusted LAN; do not expose the port to the internet.
No service, permanent pairing, UAC/lock-screen control or unattended authorization is implemented.

Build on each Windows 11 PC with .NET 10 SDK:

```powershell
dotnet build src\RemoteDesktop.Transport
```

Run the host, binding explicitly to its LAN IPv4 address (loopback is the default):

```powershell
dotnet run --project src\RemoteDesktop.Transport --no-build -- host --bind 192.168.1.10 --port 9477
```

On the other PC:

```powershell
dotnet run --project src\RemoteDesktop.Transport --no-build -- viewer --address 192.168.1.10 --port 9477
```

Replace the example address with the host's actual address. If Windows Firewall blocks the connection,
allow the host application only on the intended private network; the app does not change firewall rules.
Two-PC UDP/WebRTC connectivity still needs manual acceptance.

1. Select the host monitor before approving. The host dialog defaults to **No**. No screen or input
   is available until approval and connection activation.
2. Click inside the viewer image to give it keyboard focus. Mouse movement, left/right/middle buttons,
   wheel and virtual-key events are forwarded. Letterbox margins do not move the remote cursor.
   Leaving the viewer or moving focus away releases held input. Windows-reserved shortcuts may remain local.
3. **Revoke / disconnect** on the host, or closing the viewer, ends the permission. Reopen the viewer
   to request fresh approval.
4. On a network loss the host releases input. The running viewer retries every two seconds using
   memory-only session credentials, for up to five minutes; the host is authoritative about expiry.
   Closing/restarting the viewer does not preserve those credentials.
5. Revocation, host exit, Windows lock/sign-out/session disconnect, expiry or a monitor configuration change
   require new approval. Signaling heartbeat failure is detected after about six seconds without a pong;
   socket/WebRTC failure can be detected sooner. Input stops when loss is detected, not instantaneously
   at an undetectable physical cable failure.

Host options: `--fps 1..60` (default 15), `--seconds N` (optional runtime limit; default unlimited).
The configured FPS is a cap, not a measured performance guarantee.

Tests:

```powershell
dotnet test tests\RemoteDesktop.Spike.Tests
```

Integration tests need an interactive Windows desktop. They use local WebRTC peers, synthetic video,
an automatically approved dialog belonging to the test process, and a real host reconnect lifecycle.
Remote-input unit tests use a fake OS sink; no test injects keys or mouse clicks into the desktop.
Tests do not establish two-PC LAN acceptance, visual quality or latency.

## Phase 4 - provider-neutral HTTPS/WSS foundation

The [signaling server](src/RemoteDesktop.Signaling) routes authenticated native clients over HTTPS/WSS.
Both host and viewer make outbound connections; the home host does not open a TCP signaling port in this mode.
The [shared protocol](src/RemoteDesktop.Protocol) targets plain .NET 10, so the server is not tied to WinForms
or Windows capture libraries. Hosting and TURN provider selection remain open.

**This is not yet internet/NAT acceptance.** ICE/STUN/TURN configuration, short-lived relay credentials,
forced-relay tests and deployment are still pending. Local peers can connect directly, but that says nothing
about two different NATs. Do not expose this development setup publicly as a completed remote-access service.

### Local setup

1. Build the solution:

   ```powershell
   dotnet build RemoteDesktopLite.slnx
   ```

2. Prepare a trusted localhost development certificate:

   ```powershell
   dotnet dev-certs https --trust
   ```

   This command changes the local development certificate trust store; run it yourself after reviewing the
   prompt. Production requires a valid certificate for the real server hostname. Clients do not bypass
   certificate checks or fall back to plaintext.

3. In PowerShell, generate an owner credential and start the server in a child process that inherits it:

   ```powershell
   $env:RDL_OWNER_TOKEN = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
   Start-Process dotnet -ArgumentList @('run', '--project', 'src\RemoteDesktop.Signaling', '--no-launch-profile')
   ```

   The server defaults to `https://localhost:7443`; `/health` reports readiness. Keep the generated credential
   private. Do not paste it into chat, commit it, or include it in a command-line argument.
   This is a server-owner bearer credential, not a future device private key.

4. In the original PowerShell session (with the same inherited owner credential), run:

   ```powershell
   dotnet run --project src\RemoteDesktop.Transport --no-build -- host --server https://localhost:7443
   ```

5. In another terminal, start the viewer (it does not need the owner credential):

   ```powershell
   dotnet run --project src\RemoteDesktop.Transport --no-build -- viewer --server https://localhost:7443
   ```

   Copy the `room-id:secret` invitation from the host's read-only field into the viewer's private invitation
   dialog. Share it only with the intended participant through a separate trusted channel. The first
   connection must occur within 15 minutes. The host still approves viewing and control explicitly.
   Device-key pairing is not implemented; the signaling server is trusted with session metadata.

After activation, network loss retains the session for up to five minutes using the same invitation credentials
and host-side reconnect secret. Failed attempts do not extend this window. Explicit disconnect/revocation,
host exit or Windows session loss require a new invitation/approval; restarting the signaling server loses
its memory-only rooms and also requires a new invitation. The host prepares a fresh invitation when a room
is reported expired or revoked. Direct LAN mode is still available only when `--server` is omitted; it is not
an automatic fallback if WSS fails.

### Server limits and validation

- Separate, random 256-bit host/viewer credentials; server stores their hashes.
- At most 100 rooms; at most one host and one viewer connection per room.
- HTTP/WebSocket admission: 120 requests/minute across the single service instance (a simple global limit).
- Signaling: 64 KiB per JSON message, 100 messages/second per connection; role-restricted message types.
- Room/invitation secrets, owner tokens and SDP are not written to application logs.

The test suite covers HTTP rejection, TLS trust failure, authenticated WSS/WebRTC exchange, room isolation,
role/duplicate-connection rejection, invitation/resume expiry, revocation and exact admission limits.
TLS fixtures pin only their own generated certificate; no test installs a trusted root or turns off
certificate validation in production clients. Manual native-UI WSS smoke testing with the trusted development
certificate and the outstanding two-PC LAN/NAT checks remain acceptance work.
