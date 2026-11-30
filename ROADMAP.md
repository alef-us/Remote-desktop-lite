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
  acceptance, production coturn interoperability, hosting/deployment and two different NAT networks.
  ICE/credential and local forced-relay implementation is described below. Phase 4 is not accepted as an internet release.
- No provider has been selected or purchased, no server has been deployed, and no development trust-store
  change was performed by the assistant. Local run instructions are in [README](README.md).

#### ICE/STUN/TURN implementation (2026-11-30)

- Added provider-neutral, bounded STUN/UDP and TURN UDP/TCP configuration on the broker. Both native WSS
  clients fetch it for every new/resumed peer using their own room-role credentials over validated HTTPS.
  Direct LAN remains unchanged. Empty ICE settings explicitly support local development, not NAT acceptance.
- The broker issues one-hour coturn REST credentials; the shared secret stays server-side. Expired/revoked
  rooms and invalid role/room tokens cannot issue credentials. Existing HTTP admission limits apply.
  Issued relay credentials are not instantly revocable and are separate from host desktop permission.
- Added `--relay-only` on both clients, a fail-closed check of the actual local nominated relay candidate,
  and persistent safe path diagnostics without endpoints, SDP or credentials.
- Connections with provisioned TURN credentials restart 30 seconds before expiry using the existing
  authenticated five-minute resume flow and newly fetched credentials. This intentionally causes a brief
  interruption, even on a direct path; issuance never extends host permission.
- Verified real local TURN-over-UDP and TURN-over-TCP allocations carrying VP8 and DataChannel traffic
  over WSS-negotiated WebRTC. Tests exercise rejected credentials with no direct fallback for the 20-second
  setup deadline, exact renewal timing, coturn-compatible HMAC and room-role/expiry authorization.
  The isolated experimental test relay is not production coturn; its static credential mode is used
  because its own REST derivation differs from coturn.
- **TLS limitation:** SIPSorcery 10.0.17 accepts any certificate for TURN TLS. `turns:` is explicitly rejected;
  no validation bypass, silent downgrade or TLS/443 compatibility is claimed. WebRTC and HTTPS/WSS protections
  remain enabled. Revisit this after a validated dependency fix/replacement.
- Deployment configuration, quotas/peer-address restrictions and a reproducible UDP/TCP-only forced-relay
  acceptance procedure are in [README](README.md#ice-and-temporary-turn-credentials).
- Local validation: Release build succeeded with no warnings/errors; complete regression suite:
  **65 passed, 0 failed, 0 skipped** (49 existing cases plus 16 ICE/relay cases). Whitespace checks passed.
- **Still pending:** deployed coturn credential/interoperability checks, public STUN and real direct/relay
  paths behind different NATs, native UI/OS input/lock/UAC acceptance, hour-long credential rotation, hosting
  and traffic-cost measurement. No VPS was purchased or deployed; Phase 4 remains unaccepted as an internet release.

### 5. Device identity and pairing

#### Agreed scope (2026-11-28)

Plan persistent identity and mutual pairing for the native Windows applications. The user also approved
automatic access for explicitly selected trusted devices in this phase; service-managed unattended access
and startup after reboot remain Phase 6. Phase 5 now has a locally tested prototype, not two-PC acceptance.

- Pairing and automatic access are separate permissions. Pairing alone does not remove session confirmation.
  Automatic access is off by default and must be enabled locally on the host for each trusted controller.
- Automatic access works with the host application running in the available, unlocked interactive session.
  It does not provide Windows login, lock-screen/UAC control, a Windows service or automatic startup.
- Verify the initial pairing through an independent trusted channel using public-key fingerprints/QR.
  HTTPS/WSS remains mandatory, but the broker must not be able to substitute a paired device's identity.
- Store a protected, non-exportable private key in the Windows profile. Losing the key or reinstalling
  without it requires new pairing; key export, backup and recovery are out of scope.
- Identity belongs to an application installation/Windows profile, not a hardware identifier, IP address
  or display name. Specify service/agent access to identity before Phase 6; do not assume a Session 0
  service can read the interactive user's key or copy it into a service account.

#### Disconnect and trust controls (agreed)

| Local host action | Current session | Next connection |
|---|---|---|
| Disconnect session | Stop capture/input, release held input, invalidate the session and its resume secret | Pairing and automatic-access permission remain; a new authenticated connection may be accepted without host confirmation |
| Disable automatic access | End the current session and invalidate its resume permission | Keep pairing; require host confirmation for new sessions until automatic access is explicitly enabled again |
| Forget device | End the current session and invalidate its resume permission | Remove local trust and automatic-access permission; require fresh pairing before trusted access |

After explicit disconnect, the native viewer stops its reconnect loop; the user can initiate a new connection.
This is viewer UX, not a host-side ban: a trusted client retaining automatic permission can initiate a fresh
request. Use Disable automatic access or Forget device when future automatic connections must be prevented.
Automatic access does not bypass a denial of the current request.

Network loss keeps the existing five-minute resume policy. Resume requires the same paired identity,
the session-bound secret and fresh proof bound to the replacement connection; failed attempts do not
extend the deadline. Expiry ends resume permission, not persistent pairing or automatic-access permission.
A later connection is a new authenticated session, with consent unless automatic access is enabled.
Lock/sign-out and application exit invalidate the active session and resume secret; no control is allowed
in a locked/unavailable session. Persistent trust does not make an old session valid after restart/unlock.

#### Implementation order

1. **Specify identity and authorization before coding.** Define versioned public-key encoding, device ID,
   a bounded signed handshake transcript, permissions and lifecycle states. The implementation uses
   Windows CNG ECDSA P-256/SHA-256 and standard .NET cryptography; local persistence and non-exportability
   checks passed. Wire signatures use fixed-size IEEE P1363 encoding, not a custom signature algorithm.
2. **Add protected local identity and trust storage.** Generate/load the non-exportable key; restrict
   key/store access to the owning Windows profile. Persist pinned peer public keys and host-owned policy
   atomically. Missing/corrupt keys or policy must produce a visible error and fail closed, not silently
   create a replacement trusted identity. Provide an explicit reset/re-pair path.
3. **Implement mutual pairing.** Use a short-lived invitation (retain the current 15-minute limit) to
   start pairing, not to grant desktop access. Show both identities and require local confirmation after
   fingerprint/QR verification through an independent channel. Bind confirmation to the exact keys and
   attempt, reject expired/reused attempts, and handle interrupted or one-sided completion explicitly.
   Device names are labels, not proof; use full public-key fingerprints rather than inventing a short
   numeric verification scheme. Never silently replace a pinned key on mismatch.
4. **Authenticate every session and resume.** Require mutual fresh proof of private-key ownership.
   Bind signatures to protocol version, both identities/roles, a unique attempt, fresh challenges,
   session ID, requested permissions and both negotiated WebRTC DTLS fingerprints. Specify canonical
   encoding, size limits, timeouts and replay rejection before implementation. Verify the proof and
   host policy before capture/input or activation; retained pairing is not a bearer reconnect credential.
   Keep server routing/admission credentials separate from endpoint authorization; evolve the current
   broker/client message contract consistently without relying on the owner token as device identity.
5. **Add local policy and UI.** List trusted peers, show verified identity and authentication failures,
   enable automatic access explicitly per controller, and implement the three distinct controls above.
   Bound grants to the allowed view/control scope and selected monitor; a client cannot expand them.
   Keep unpaired attended invitations working without granting persistent trust or automatic access.
6. **Test and document.** Add focused identity/store, pairing, handshake/replay, policy and revocation tests;
   exercise real HTTPS/WSS/WebRTC integration. Then run two-PC acceptance with the private keys retained
   across application restarts and automatic startup still disabled.

#### Acceptance

- Both peers recognize the pinned counterpart after application restart. Private keys never appear in the broker,
  repository, logs or invitations; no private-key export is provided.
- Wrong fingerprints, changed keys, signatures from another device, replayed/expired pairing or session
  proofs, role/session/DTLS substitution and corrupt trust state fail closed before screen/input.
  A broker that substitutes identities cannot pass independent pairing verification or impersonate a
  paired device; availability and metadata protection are not guaranteed against a malicious broker.
- Pairing alone still requires consent. Only an explicitly enabled peer gets a new automatic session;
  another peer cannot inherit its rights or broaden permissions.
- Disconnect invalidates resume and stops viewer retries, while a deliberate new connection can use the
  retained automatic grant. Disabling automatic access requires consent next time; forgetting requires
  new pairing. Both restrictive actions stop current access and invalidate resume immediately.
- Network-loss resume is limited to five minutes and the same identity/permissions. Expiry, denial,
  lock/sign-out, key loss and application exit never revive the previous session or leave held input.
- Key loss is recoverable through explicit reset and new pairing; neither peer silently trusts a new key.
  Service-account key access and lock-screen control are not claimed.

Planning and local implementation can proceed before Phase 4 acceptance. A usable internet release still
requires the outstanding Phase 3 two-PC checks and Phase 4 TLS/UI, STUN/TURN, deployment and different-NAT
acceptance; Phase 5 does not substitute for those transport checks.

#### Local implementation

- Added Windows-profile CNG identity, owner-restricted atomic trust storage, explicit reset after key/store
  loss and fail-closed handling of corrupt/concurrently changed policy. Keys are non-exportable; no TPM,
  export/backup or service-account migration is claimed.
- Native WSS applications now perform mutual fresh identity proof. Pairing requires full-fingerprint
  verification through an independent channel and signed confirmation from both peers; interrupted
  completion is visible and cannot enable automatic access.
- Signed negotiation binds the identities, fresh nonces, requested authorization mode, session/resume,
  exact grant and both SDP descriptions/DTLS fingerprints. Activation is signed; no native WSS downgrade
  to legacy unsigned negotiation is allowed. Explicit direct LAN behavior is preserved.
- Added per-controller opt-in automatic view/control grants restricted to a selected monitor name/bounds,
  trusted-device UI and separate disconnect/disable/forget actions. Input stops on interactive/Secure Desktop
  unavailability; no automatic startup or Windows service is added.
- Added stable host routing so paired clients do not need a new invitation for every new session. Owner-
  authenticated registration admits only locally paired public keys; viewers prove ownership with a
  single-use, two-minute routing challenge. These admission credentials do not replace endpoint permission.
  Routing remains memory-only on the server; the running host registers again after expiry/restart.
- Local tests include real mutual WSS pairing and signed WebRTC video/input/resume, CNG persistence and
  non-exportability, invalid/replayed/substituted proofs, policy corruption, monitor-scoped automatic
  access, actual host disconnect/disable/forget UI, routing authorization and exact challenge expiry.
- Release build and complete regression suite: **49 passed, 0 failed, 0 skipped**. Whitespace validation
  passed; source/tests and published documentation remain English.
- **Pending acceptance:** independent manual pairing on two PCs, production native WSS UI with valid TLS,
  real OS input and lock/UAC/session changes, all outstanding Phase 3/4 LAN/NAT/relay/deployment checks.
  Run instructions and recovery limits are in [README](README.md).

### 6. Service-managed unattended access

Extend Phase 5's explicitly enabled automatic access with service/agent lifecycle and startup after reboot.
Access remains limited to trusted devices with host-owned authorization; pairing alone is insufficient.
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
