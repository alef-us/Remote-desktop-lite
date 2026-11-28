# Remote Desktop Lite — Roadmap

Status: Proposed plan, 2026-11-27. No dates have been scheduled yet.
Phase 1 is implemented and conditionally accepted; see [Technical debt](#technical-debt-phase-1).
Requirements and open decisions: [specification](SPECIFICATION.md).

## Overall Plan

| Phase | Goal | Verifiable outcome |
|---|---|---|
| 1. Local spike: screen capture and input | Test Windows APIs without network infrastructure | Local viewing of captured screen and safe input testing |
| 2. Transport spike and client selection | Evaluate WebRTC, encoding, and rendering on a candidate client | Screen transmission between two processes; technology stack decision |
| 3. Attended access over LAN | Integrate viewing, input, and basic security | Authorized control of a second PC on the local network |
| 4. Internet and NAT — first release | Add public signaling and TURN | Attended session between two networks behind NAT |
| 5. Device identity and pairing | Establish device trust based on keys | Verified pairing, proof of key ownership, and revocation |
| 6. Unattended access | Implement the target mode for a trusted device | Connection without manual confirmation when the mode is explicitly enabled |
| 7. Operations and improvements | Simplify everyday use | Installation/updates, diagnostics, and measurable quality improvements |
| Later: Wake-on-LAN | Evaluate separately from remote desktop | Verified wake-up delivery on the target network or a separate utility |

The phases follow their dependency order. Visible status, permission enforcement and error handling are
included in the relevant phase rather than deferred until Phase 7. Phase 3 has an explicit isolated-LAN
security exception; protected signaling and participant authentication are required before Phase 4 access.

## Phase 1 — Local Spike: Screen Capture and Input

### Why start here

The original plan listed "screen capture and input" with "control over LAN" as the result, but LAN control
already needs a network transport. Phase 1 therefore only validates the Windows APIs locally; transport comes
next. It does not prove NAT traversal and does not fix the final architecture.

### Scope

- One Windows 11 PC, ordinary user rights, interactive desktop.
- One minimal diagnostic project; no premature solution structure.
- Capture of one explicitly selected monitor with a local preview window.
- Windows Graphics Capture and SendInput as starting candidates.
- No network, signaling, WebRTC, service, pairing or unattended access.
- Synthetic input is directed only at the app's own test window after local permission.

### Acceptance

| Check | Criterion | Status |
|---|---|---|
| Capture | Preview updates with the selected desktop; start/stop is reproducible | Passed |
| Frame data | Frames expose correct size and timestamp for the next spike | Passed (by design; not covered by a dedicated test) |
| Display change | After a resolution/DPI change sizes update or a clear error is shown | **Not verified** (code path exists) |
| Input permission | Before permission and after revocation no synthetic input is sent | Passed |
| Input | Test window records expected moves, clicks, wheel and keys | Passed |
| Coordinates | Centre and edges verified at 100% and at least one other DPI; offset when a second monitor exists | Partial: 100% only, one monitor |
| Teardown | Stop or loss of permission releases synthetic held keys and buttons | Passed |
| Windows limits | Lock / unavailable desktop yields an explicit status, no bypass attempt | **Not verified** |
| Stability | 10 minutes of capture and 10 start/stop cycles without a crash | Passed |

Measured on the development machine (1920x1080, 100% DPI, debug build): 10 minute run, 10,896 frames,
about 18 FPS with the animation load; frame age before preview paint 17 ms average, 217-335 ms maximum across runs; process CPU
about 4-6%; working set 121-132 MB; 10/10 start/stop cycles. These are local metrics, not remote-session latency;
GPU usage was not measured. Raw results: [reports/](reports).

## Technical debt (Phase 1)

Manual checks that close the "not verified" items. Run them before relying on Phase 1 in later phases;
record results in `reports/` and update the acceptance table.

1. **DPI scale.** Settings > System > Display > Scale = 125% (then 150%). Start the app, start capture,
   run "Input self-test". Expect: preview keeps working, coordinate checks pass. Restore 100%.
2. **Resolution change.** Change the resolution while capture is running. Expect: frame size updates
   or an explicit error; no crash. Restore the resolution.
3. **Session lock.** Start capture, allow input, press Win+L, unlock. Expect: input permission is off,
   the log shows the session event, no stuck keys/buttons, and input is not re-enabled automatically.
4. **UAC / elevated windows.** Trigger a UAC prompt and open an elevated window. Expect: the secure
   desktop is not captured, input is not applied there, and any rejection is reported as a failure
   (UIPI), not as success. Do not attempt to bypass.
5. **Second monitor** (when available). Select the non-primary monitor; run the self-test. Expect:
   edge/centre checks pass with the monitor offset.
6. **Frame age spike.** Find the cause of the 217-335 ms maximum (GC, UI thread, capture pool) before measuring
   transport latency.
7. **Known limitation.** The yellow capture border cannot be disabled with the current SDK contract.

## Next phases

### 2. Transport spike

Check compatibility of the Windows host, WebRTC library, video encoder and client. Compare browser and
native clients based on a working experiment. Start with local processes and viewing only. Result:
a transmitted image and a justified stack choice. Remote input is not needed yet.

Decisions for the first iteration:
- Host: SIPSorcery (pure .NET WebRTC) with software VP8 encoding. A working pipeline comes first.
- Client: native .NET viewer first; a browser viewer may be compared later.
- Signaling: a trivial local TCP channel between two processes (no hosting yet).
- Encoding decision (2026-11-28): keep software VP8 for the current spike. Hardware H.264 is an optional
  acceleration candidate, not a prerequisite for continuing development; see the decision below.
- Native libwebrtc is not selected. A maintained Windows/.NET wrapper has not been established in this
  investigation; hardware encoding does not itself require switching away from SIPSorcery.

Progress (project `src/RemoteDesktop.Transport`, run `RemoteDesktop.Transport.exe host` and `... viewer`):
- Working loopback: Phase 1 capture -> VP8 (libvpx via SIPSorceryMedia.Encoders 10.0.4) -> SIPSorcery WebRTC -> native
  WinForms viewer, 1920x1080, two local processes, TCP signaling.
- First numbers (software VP8, debug build, loopback): ~13 FPS at a configured send limit of 15 FPS;
  the measured encode-and-send section takes ~35-40 ms/frame. This does not establish encoding as the sole
  bottleneck: capture cadence, scheduling and sending also affect throughput, and WGC emits changed frames.
  Host CPU was 8-12% of all cores; the viewer decodes ~13 FPS. Not yet measured: end-to-end latency, bitrate, quality.
- Note: `SIPSorceryMedia.Encoders` 0.0.13 is binary-incompatible with SIPSorcery 10.x (different VideoCodecsEnum
  values, missing converter methods); use 10.0.4.

#### Hardware H.264 decision

**Not required now; retain it as an optional future acceleration path.** No agreed FPS, latency or quality
target has failed, and the short debug loopback run cannot justify a mandatory codec migration.
H.264 is a codec; hardware acceleration is a separate capability and does not guarantee better quality
or lower end-to-end latency.

- The current machine exposes virtual AWS display adapters in the Windows inventory. Hardware H.264
  availability is **unverified**, not proven absent; adapter names alone cannot establish encoder support.
- First candidate: enumerate H.264 hardware encoder MFTs with Media Foundation
  (`MFTEnumEx`, `MFT_ENUM_FLAG_HARDWARE`), then activate and test an encoder on the actual host.
  A software Media Foundation H.264 encoder is not evidence of hardware acceleration.
- Prefer Media Foundation as the first Windows integration candidate; consider direct NVENC only when
  an eligible NVIDIA GPU is confirmed and there is a measured reason for a vendor-specific integration.
- A future H.264 experiment must cover frame conversion (for example BGRA to NV12), low-latency settings,
  WebRTC codec negotiation/packetization, keyframes and a compatible decoder in the native .NET viewer.
  Replacing just the host encoder is insufficient. The current bitmap/readback path is not zero-copy.
- Adopt hardware H.264 only after comparable runs on the target hardware show a useful improvement against
  agreed targets. Preserve VP8 for machines without usable acceleration; report the selected codec and
  any fallback explicitly. No H.264 implementation is included in this decision.

References: [Microsoft H.264 encoder](https://learn.microsoft.com/en-us/windows/win32/medfound/h-264-video-encoder)
and [Media Foundation encoder enumeration](https://learn.microsoft.com/en-us/windows/win32/api/mfapi/nf-mfapi-mftenumex).

#### Technical debt / deferred validation (Phase 2)

Deferred by the user on 2026-11-28; Phase 2 remains a working prototype, not fully validated.

1. **Latency, quality and report.** Measure capture-to-display latency, bitrate and text/motion quality;
   agree numeric targets and record a reproducible report before claiming release-quality viewing.
2. **FPS and pipeline improvements.** Profile capture, conversion, encoding, sending and rendering separately
   in a Release build. Evaluate bounded encode/send separation and resolution/bitrate adjustments only after
   identifying the bottleneck; do not create an unbounded frame queue.
3. **Browser viewer comparison.** Optional later comparison; native .NET remains the selected client.

### 3. Attended access over LAN

Add the input channel, session establishment, host confirmation, an active-session indicator and disconnect.
User decision (2026-11-28): assume an isolated, trusted LAN for this prototype. Defer TLS signaling and
persistent device identity, but retain WebRTC encryption and explicit host permission before screen/input.
Unprotected signaling is vulnerable to interception and substitution; do not expose this prototype to the
internet or present it as secure unattended access.

Reconnect policy:
- A detected network interruption immediately stops input and releases held keys/buttons.
- Retain host-side permission for **5 minutes**, measured from the detected interruption. The same client
  may resume without another confirmation by proving possession of a session-bound reconnect secret;
  matching an IP address is insufficient. Failed attempts do not extend the window.
- Bind the replacement WebRTC connection to the resumed session; restore only the previously approved
  permissions and monitor. Do not send screen data or accept input before successful resume validation.
- Expiry, explicit revocation, local disconnect, Windows lock, sign-out or host exit invalidate permission
  and the reconnect secret immediately. This is temporary session resumption, not unattended authorization.

Keep session authorization separate from UI confirmation, so future trusted-device authorization can use
the same session lifecycle. Capture/input remain in the interactive agent; a future coordinating service
must not assume it can capture the desktop from Session 0. No service or permanent pairing is added here.

Verify two PCs, viewer coordinates, network loss, successful same-client resume within the window, rejection
of an invalid secret, expiry after five minutes, and immediate invalidation on revocation or lock.

Implementation progress:
- Host/viewer UI, explicit approval before screen/input, ordered DataChannel control and a session-bound
  in-memory reconnect secret are implemented in `src/RemoteDesktop.Transport`.
- The host defaults to loopback, port 9477; an explicit `--bind` enables LAN listening. Signaling messages
  are length-prefixed and bounded; ICE candidates arriving before SDP are buffered with a limit.
- Local tests cover real VP8/DataChannel exchange, host consent, same-session reconnection after socket loss,
  explicit disconnect invalidation, input release/mapping, invalid messages and the exact five-minute expiry.
- **Not accepted yet:** two physical PCs over LAN, real viewer-to-host OS input, manual lock/UAC/DPI checks,
  firewall/network-loss scenarios and the previously deferred performance/quality measurements.
  Run instructions and limitations are in [README](README.md).

### 4. Internet and NAT

Choose hosting and deploy signaling/STUN/TURN (and the web page over HTTPS for a browser client). Test different
networks, direct and forced-relay paths, available TURN protocols and traffic cost. Run first-release
acceptance from the specification.
Before exposing the host or signaling to untrusted networks, remove the Phase 3 LAN exception: protect
signaling, authenticate participants, and bind their authorization to the negotiated WebRTC session.
Persistent device pairing remains Phase 5; internet participant authentication cannot wait for it.

#### Phase 4 planning (2026-11-28)

Agreed: no VPS/domain is available yet; compare hosting before selecting a provider. For the first attended
internet release, use a temporary secret invitation plus host confirmation, with trusted HTTPS/WSS signaling.
The signaling service is trusted with connection metadata; independent device-key verification remains Phase 5.
An invitation alone must never authorize capture/input.

Implementation order:
1. Introduce outbound HTTPS/WSS signaling for both native clients, retaining direct LAN mode explicitly.
   Keep host consent and the five-minute resume policy independent of how signaling messages are transported.
2. Add authenticated, bounded session routing: separate host and viewer credentials, expiring invitations,
   limited sessions/message sizes/request rates, and no credential or SDP logging. Bind approval to the
   connection negotiated through the authenticated signaling channel.
3. Configure ICE/STUN/TURN without tying clients to one provider. Keep relay credentials outside source code;
   provision short-lived TURN credentials through the authenticated service.
4. Verify supported TURN transports in the actual SIPSorcery version, not just in the provider documentation.
   Exercise direct and forced-relay modes, then deploy HTTPS/WSS and TURN after choosing hosting.
5. Accept Phase 4 only after two PCs behind different NATs connect without port forwarding; verify denial,
   network loss/resume/revocation, direct/relay paths and the first-release requirements. Local tests cannot
   establish internet/NAT acceptance or replace the outstanding Phase 3 two-PC checks.

#### Hosting comparison

Public prices checked on 2026-11-28; estimates, not a selected plan or a purchase. Domain, tax, backups and
extra traffic are not included. Server sizing and region must be confirmed before ordering.

| Option | Indicative recurring cost | Trade-off |
|---|---|---|
| Hetzner Cloud + self-hosted signaling/coturn | Shared plans advertised from EUR 5.49/month excluding VAT; primary IPv4 billed separately; traffic allowance depends on plan/region | One provider and control over TURN; maintain Linux, TLS and relay limits; cheapest advertised plan availability is not guaranteed |
| DigitalOcean + self-hosted signaling/coturn | USD 6/month for 1 GiB RAM, 1 vCPU, 1,000 GiB outbound transfer; USD 0.01/GiB excess | Straightforward baseline; actual memory sufficiency needs testing; 2 GiB plan is USD 12/month |
| Small signaling VPS + Cloudflare Realtime TURN | VPS cost plus TURN: first 1,000 GB/month free (shared with SFU), then USD 0.05/GB billed egress | Less TURN maintenance and a global relay network; adds provider/API dependency; client compatibility still needs verification |

TURN is not application signaling: a managed TURN service does not remove the need for session routing,
authentication and host approval. No SFU/media-processing service is required for the current one-to-one design.
Example only: 1 Mbit/s for one hour is about 0.45 GB of payload; 5 Mbit/s is about 2.25 GB/hour.
Actual relay billing depends on the path, protocol overhead and provider accounting; the app's bitrate and
relay share have not been measured. Direct sessions do not carry video through TURN, but fixed VPS costs remain.

Recommendation for a first self-hosted deployment: one small VPS with signaling and coturn, if maintaining
Linux is acceptable. A signaling VPS plus managed TURN is a reasonable alternative when avoiding TURN
operations matters more. Provider selection remains open. The user approved implementing shared components
locally first, with a 15-minute initial invitation and the existing five-minute resume policy.

Sources: [Hetzner pricing](https://www.hetzner.com/cloud/),
[Hetzner billing and primary IPs](https://docs.hetzner.com/cloud/billing/faq/),
[DigitalOcean plans](https://www.digitalocean.com/pricing/droplets),
[DigitalOcean bandwidth](https://docs.digitalocean.com/platform/billing/bandwidth/),
[Cloudflare TURN pricing](https://developers.cloudflare.com/realtime/turn/faq/).

#### Common foundation implementation

- Added a platform-neutral protocol project and an ASP.NET Core HTTPS/WSS broker. Both native clients have
  an explicit outbound `--server` mode; direct LAN mode remains separate and never serves as a WSS fallback.
- Room creation requires a server-owner credential from the environment. Each room has separate host/viewer
  credentials, a 15-minute initial invitation, role-restricted routing and bounded resource/message rates.
- Host approval, DataChannel input, revocation and five-minute resumption are preserved across the signaling
  abstraction. Persistent device pairing and unattended authorization are not added.
- Local validation: **40 passing tests**, including the Phase 3 regressions, real authenticated WSS/WebRTC
  exchange, role/room isolation, TLS trust rejection and exact expiry/admission limits.
- **Pending:** manual native-UI WSS smoke testing with trusted development TLS, outstanding Phase 3 two-PC
  acceptance, ICE/STUN/TURN configuration and credentials, actual supported TURN transports/forced relay,
  hosting/deployment and two different NAT networks. Phase 4 is not accepted as an internet release.
- No provider has been selected or purchased, no server has been deployed, and no development trust-store
  change was performed by the assistant. Local run instructions are in [README](README.md).

### 5. Device identity and pairing

Define the trust model and protocol, protected key storage, pairing confirmation, proof of private-key
ownership, replay protection and device revocation. Choose certificate/token formats only when needed.

### 6. Unattended access

Enable only by explicit owner configuration and only for trusted devices.
Architecture approved by the user on 2026-11-28: a Windows service in Session 0 for coordination and agent
lifecycle, plus an agent in the target interactive user session for capture/input, connected through protected
local IPC. Interactive describes the Windows session, not a requirement for manual user participation.
Startup after reboot and handling of user sessions remain to be specified; the service does not itself capture
the user's desktop from Session 0. Lock screen and Secure Desktop support is not implied.

### 7. Operations and improvements

Installation, secure updates, audit, key rotation, error recovery. Optimize bitrate, resolution and encoding
based on measurements. Basic logging and error handling must appear earlier.

### Later: Wake-on-LAN

Verify adapter power, PC settings and a magic-packet delivery host in the home network. Signaling/TURN alone
does not wake a PC.
