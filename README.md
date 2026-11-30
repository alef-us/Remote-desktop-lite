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

**This is not yet internet/NAT acceptance.** Provider-neutral ICE configuration, temporary coturn-compatible
credentials and local forced-relay tests are implemented. Production coturn interoperability, deployment and
two different NATs remain unverified. Do not expose this development setup publicly as a completed
remote-access service.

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
   connection must occur within 15 minutes. Select unpaired attended access or Pair a new device.
   Attended access and initial pairing still require host confirmation. See Phase 5 below for trusted access.
   The signaling server remains trusted with session metadata, not with paired-device private keys.

After activation, network loss retains the session for up to five minutes using the same invitation credentials
and host-side reconnect secret. Failed attempts do not extend this window. Explicit disconnect/revocation,
host exit or Windows session loss invalidate the current session. Unpaired access requires a new invitation/
approval; paired access can establish a fresh authenticated session through stable device routing.
Restarting the signaling server loses its memory-only rooms/routes; the running host registers again.
The host prepares a fresh invitation when a room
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

### ICE and temporary TURN credentials

Configure these variables **only in the signaling server's environment**, then restart that server:

| Variable | Value |
|---|---|
| `RDL_STUN_URLS` | Optional semicolon-separated `stun:host[:port]` URLs (UDP) |
| `RDL_TURN_URLS` | Optional semicolon-separated `turn:host[:port]?transport=udp` or `...?transport=tcp` URLs; omitted transport means UDP |
| `RDL_TURN_SECRET` | Required with TURN: a random 64-character hexadecimal secret, exactly matching coturn's `static-auth-secret` |

At most eight URLs in total are allowed. Invalid/duplicate URLs, credentials embedded in URLs, incomplete
TURN configuration and unsupported transports fail explicitly. With neither STUN nor TURN configured,
local host candidates still work for development; the application initially reports that no STUN/TURN is
configured. This is not a NAT traversal guarantee. Relay-only mode rejects that configuration.

Example addresses (replace them with your deployed relay; do not use these example hosts):

```powershell
$env:RDL_STUN_URLS = 'stun:relay.example.net:3478'
$env:RDL_TURN_URLS = 'turn:relay.example.net:3478?transport=udp;turn:relay.example.net:3478?transport=tcp'
```

Generate the shared secret privately using the same random generator as the owner token. Provision it
securely to the broker and coturn, never to client installations or source control. The HMAC key is the
literal hexadecimal text, not its hex-decoded bytes. Do not print it into logs or paste it into chat.
If starting the broker with `Start-Process` from a shared local setup terminal, remove
`Env:\RDL_TURN_SECRET` from that terminal after the broker inherits it and **before** starting either client.
Client applications do not read this secret; they retrieve temporary credentials over validated HTTPS.

The room-role authenticated `GET /api/rooms/{id}/{role}/ice` endpoint returns ICE configuration with
`Cache-Control: no-store`; credentials are never placed in URLs. Host and viewer use their own admission
tokens, not the owner token. Expired/revoked rooms and wrong-room/wrong-role tokens cannot mint credentials.
The existing global 120 requests/minute limit also covers this endpoint.

TURN uses coturn REST authentication: username
`unix-expiry:room-id:role:random-id`, password `base64(HMAC-SHA1(shared-secret, username))`.
HMAC-SHA1 is required by this compatibility protocol, not used for device signatures. Credentials last one
hour and are fetched afresh for every peer connection. Both clocks must be synchronized. Thirty seconds
before expiry, a connection with provisioned TURN credentials is deliberately interrupted and the existing
authenticated five-minute resume flow obtains fresh credentials; a brief image/input interruption is
expected, even if the selected path was direct. Permission is not extended by credential issuance, and a
failed refresh never falls back to empty ICE settings.

Temporary TURN credentials authorize relay use, **not desktop access**, and are not instantly revocable.
Forgetting a device/disconnecting prevents new issuance once the broker revokes the room, but an already
issued credential can still create relay allocations until its expiry. Existing allocations can outlast
credential expiry according to coturn policy. Apply relay quotas and allocation-lifetime limits independently;
native host permission still stops screen/input immediately.

#### Transport compatibility and diagnostics

| Transport | Current status with SIPSorcery 10.0.17 |
|---|---|
| STUN/UDP | Configurable; public STUN/NAT acceptance remains pending |
| TURN-over-UDP | Real local relay test carries VP8 and DataChannel traffic |
| TURN-over-TCP | Real local relay test carries VP8 and DataChannel traffic; relay-to-peer leg remains UDP |
| TURN-over-TLS (`turns:`) | **Rejected**, because this library version accepts any TURN TLS certificate |
| TURN-over-DTLS / RFC 6062 TCP relay | Not enabled or claimed |

No certificate-validation bypass or silent TLS-to-TCP downgrade is added. HTTPS/WSS validation and WebRTC
DTLS/SRTP remain enabled. Plain TURN TCP/UDP exposes relay transport metadata; it is not TURN TLS.
Networks requiring validated TURN TLS/443 may remain unsupported until the dependency is fixed/replaced.
The exact-version TLS implementation is in
[RtpIceChannel.cs](https://github.com/sipsorcery-org/sipsorcery/blob/v10.0.17/src/SIPSorcery/net/ICE/RtpIceChannel.cs).

Add `--relay-only` to **both** WSS clients to forbid direct fallback:

```powershell
dotnet run --project src\RemoteDesktop.Transport --no-build -- host --server https://your-server --relay-only
dotnet run --project src\RemoteDesktop.Transport --no-build -- viewer --server https://your-server --relay-only
```

For a same-PC smoke test, retain the separate viewer `--identity-directory` described below.
The dedicated ICE status line reports the nominated pair's local/remote candidate types, whether a relay
candidate is selected, media protocol and local TURN transport. It never prints endpoints, SDP, usernames
or credentials. `media=udp; local TURN=Tcp` means UDP media relayed over a TCP client-to-TURN connection,
not direct UDP. A missing TURN configuration or a failed allocation must not produce a direct session in
relay-only mode. The normal connection setup deadline remains 20 seconds.

#### coturn deployment and two-network acceptance

Use maintained coturn on a separately administered server, not the experimental in-process relay used by
tests. A starting configuration (substitute the hostname and privately provision the secret) is:

```ini
realm=relay.example.net
fingerprint
use-auth-secret
static-auth-secret=REPLACE_PRIVATELY_WITH_THE_SAME_64_CHARACTER_SECRET
listening-port=3478
min-port=49160
max-port=49200
max-allocate-lifetime=600
total-quota=8
user-quota=2
no-tcp-relay
no-tls
no-dtls
no-cli
no-multicast-peers
denied-peer-ip=0.0.0.0-0.255.255.255
denied-peer-ip=10.0.0.0-10.255.255.255
denied-peer-ip=100.64.0.0-100.127.255.255
denied-peer-ip=127.0.0.0-127.255.255.255
denied-peer-ip=169.254.0.0-169.254.255.255
denied-peer-ip=172.16.0.0-172.31.255.255
denied-peer-ip=192.168.0.0-192.168.255.255
denied-peer-ip=::1
denied-peer-ip=fc00::-fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff
denied-peer-ip=fe80::-febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff
```

This is a template, not a deployed or fully hardened configuration. Restrict its file to the service owner.
Configure public listening/relay addresses and `external-ip` mapping if the VPS itself is behind NAT.
Deny additional provider metadata/internal/service ranges (including IPv4-mapped IPv6 where applicable);
verify that the effective rules block private/loopback relay targets. The sample intentionally cannot
relay to private-address peers; do not weaken that policy to run same-machine public-deployment tests.
Size bandwidth limits, quotas and relay ports for the intended use and monitor traffic charges.
`user-quota` is per temporary username, not per paired device; `total-quota` caps aggregate allocations.
`no-tcp-relay` disables RFC 6062, **not** the TCP client listener.

Allow inbound TCP/UDP 3478, UDP 49160-49200 and the required outbound relay traffic in both provider and OS
firewalls. HTTPS/WSS needs its own valid TLS endpoint (usually TCP 443); it is not TURN. The sample disables
TURN TLS intentionally while the native dependency cannot validate it.

Acceptance procedure:

1. Deploy valid HTTPS/WSS plus coturn, configure matching secrets privately, and test that anonymous and
   invalid/expired TURN credentials cannot allocate. Do not record credentials in the report.
2. Connect two Windows PCs behind **different NATs**, without router port forwarding. Verify consent,
   pairing/identity and actual input; record the nominated candidate types, latency/quality and relay traffic.
   Normal mode permits either a direct or relay path; a direct-path claim requires observing a non-relay pair.
3. Configure **only the UDP TURN URL**, enable `--relay-only` on both clients, and verify video/input plus
   `local=relay` on both. Repeat with **only the TCP TURN URL**, verifying `local TURN=Tcp`.
   A list containing both URLs does not independently prove both transports.
4. With relay-only still enabled, stop/block TURN or use a deliberately mismatched broker secret. Expect
   an explicit failure and no direct session within the setup deadline. Restore the configuration.
5. Test network loss/resume, explicit disconnect, disable/forget, lock/UAC and the existing DPI/monitor
   checks. Run beyond one hour to verify credential rotation and resumed authorization on real networks.
6. Confirm relay quotas, peer-address denials and bandwidth billing. Record environment, versions and
   results without IPs/secrets/SDP where unnecessary. Mark unsupported TLS-only networks explicitly.

Local regression tests use authenticated WSS and real relay allocations/DTLS/VP8/DataChannel exchange,
but an isolated loopback-only SIPSorcery test relay with issued static credentials, not deployed coturn.
That fixture's REST derivation differs from coturn, so the coturn-compatible HMAC is checked independently.
The tests also cover issuance authorization/expiry, the exact 30-second renewal boundary and rejected
credentials with no direct fallback throughout the setup deadline. They do **not** establish deployed
coturn interoperability, real network restrictions, cross-NAT acceptance or one-hour physical-PC stability.

## Phase 5 - device pairing and opt-in automatic access

The native WSS applications now use persistent Windows-profile identities, mutual key proof and signed
WebRTC negotiation. Plain direct LAN mode remains the explicitly isolated attended prototype; it does
not acquire automatic-access permissions or silently become a secured fallback.

### Pair once

1. Start host and viewer in WSS mode using the Phase 4 setup above. Each displays its own full SHA-256
   public-key fingerprint. The first run creates a non-exportable ECDSA P-256 key in the current user's
   Windows CNG software key store and a profile-local trust policy.
2. Share a private 15-minute invitation. In the viewer dialog, choose **Pair a new device**.
3. Compare **both complete fingerprints** through an independent trusted channel (in person or a trusted
   call). Do not treat data relayed by the signaling broker as an independent check. On each device,
   check the verification box and confirm pairing; the confirmation button is disabled by default.
   This implementation uses full fingerprints, not QR codes or shortened numeric codes.
4. The host still approves the initial view/control session. Pairing alone never enables automatic access.
   Interrupted pairing can leave an entry marked **pairing incomplete**. Such an entry cannot enable
   automatic access; explicitly pair again or forget it. There is no silent key replacement.

For a same-PC native smoke test, the two processes need different simulated identities. Keep the host's
default profile and start the viewer with a separate, persistent test path:

```powershell
dotnet run --project src\RemoteDesktop.Transport --no-build -- viewer --server https://localhost:7443 --identity-directory "$env:LOCALAPPDATA\RemoteDesktopLite\ViewerSmoke"
```

This isolates a test identity; it does not export or copy a private key. Use the same directory on later
test runs. Normal two-PC use needs no override. Changing the path creates another identity and requires
new pairing. `--identity-directory` is available only in explicit WSS mode.

### Allow selected devices without per-session confirmation

On the host, select the intended monitor, open **Trusted devices**, select a fully paired controller and
choose **Enable automatic**. Confirm the separate view/control warning; automatic access is off by default.
The grant is restricted to that monitor's device name and bounds. A different monitor or changed bounds
requires attended approval or explicit reconfiguration of the automatic grant.

In the viewer's connection dialog, select the saved trusted host instead of pasting an invitation.
The running host registers its stable public-key identity and admitted paired controllers with the broker.
The viewer obtains a room credential only after a fresh, single-use private-key proof; the routing challenge
expires at two minutes. An admission token is not permission to view/control: native endpoints still verify
fresh mutual proofs, their pinned keys, signed SDP (including both DTLS fingerprints), and host-owned policy.
The owner credential remains host-side; it is never given to the viewer. Names/IP addresses are not identity.

The host application must already be running in an available, unlocked interactive Windows session.
No service, startup after reboot, Windows login, lock-screen or UAC control is added.

| Host control | Result |
|---|---|
| Disconnect session | End capture/input, release held input and invalidate resume; preserve pairing and automatic grant. The viewer stops retries, but a deliberate new connection may be accepted automatically. This is not a ban. |
| Disable automatic | End current access/resume; preserve pairing. New connections require host consent until explicitly enabled again. |
| Forget device | End current access/resume; remove trust and routing admission. Trusted access requires fresh pairing. |

Network-loss resume retains the five-minute limit and requires the same device identity, session secret and
fresh connection-bound proof. Expiry does not delete pairing/automatic grants; reopen the viewer for a new
session. Explicit denial/disconnect stops its reconnect loop. Lock/sign-out, Secure Desktop unavailability
or host exit invalidate current access; restart/unlock never makes the old session valid again.
If the broker has not yet received the host's registration, a trusted connection fails explicitly; retry
after the host reports a ready invitation. Only one controller/session is supported.

### Key storage, reset and validation

Default policy location: `%LOCALAPPDATA%\RemoteDesktopLite\Identity\identity.json`.
The folder's ACL allows the current Windows profile; it stores public keys, pairing state and local grants,
not private keys. CNG stores the non-exportable signing key for that user. Writes are atomic and serialized;
unexpected store changes/loss fail closed rather than overwriting another application's changes.
Run one host instance for an identity; reopen other instances if the shared policy changes.
This protects against other ordinary Windows users, not administrators or malware running as the owner.
TPM-backed storage, private-key backup/export and service-account key access are not implemented.

A missing/corrupt/mismatched key or policy produces an explicit error and a reset confirmation defaulting
to No. Reset removes this identity and all its local trust. Other devices must forget the old entry and
independently verify fresh pairing; there is no automatic recovery or migration.

Tests cover CNG persistence/non-exportability, corrupt/lost/concurrently changed storage, incomplete pairing,
fresh mutual WSS proof, replay/role/session/grant/SDP substitution, signed WebRTC video/DataChannel delivery
and reconnect, real host monitor-scoped automatic admission and disconnect/disable/forget controls, and
owner-protected stable routing with admitted-key proof, single-use challenges and exact expiry.
Test profiles and CNG keys are created separately and deleted after use; no production identity or trust
store is reset by tests. OS input tests continue to use a fake sink or send no OS input.

**Local validation is not release acceptance.** Manual two-PC fingerprint pairing, native WSS UI, actual OS
input, lock/UAC and different-NAT/direct/forced-relay checks remain pending with the Phase 3/4 acceptance debt.
