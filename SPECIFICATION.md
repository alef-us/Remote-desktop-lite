# Remote Desktop Lite — Specification

Status: working draft for agreement; Phase 1 is conditionally accepted, Phase 3 has a locally tested
attended prototype, and Phase 4 has an HTTPS/WSS foundation. Two-PC LAN/NAT acceptance and deferred
validation are still pending. Phase 5 identity, pairing and opt-in automatic access have a local prototype;
two-PC pairing and internet release acceptance remain pending.
Plan: [roadmap](ROADMAP.md).

Explicit user decisions take precedence. Assistant suggestions are not chosen stack or approved requirements.

## 1. Purpose

A personal program to view the desktop of your own Windows 11 computer and control it with mouse and
keyboard over the internet. Both computers may be behind NAT; manual router configuration is not required.
It is a limited remote-access tool, not a full TeamViewer replacement.

## 2. Agreed requirements

| ID | Requirement | Expected result |
|---|---|---|
| R-01 | Connect over the internet without router configuration | Session between two computers in different NATed networks, no port forwarding |
| R-02 | Real-time desktop viewing | Client shows an up-to-date image; numeric quality targets are to be agreed |
| R-03 | Mouse and keyboard control | Client input is performed in the allowed user session on the host |
| R-04 | First release: attended access | The host user starts the app and explicitly allows the session |
| R-05 | Target mode: unattended access | Later: connection of a pre-trusted device without per-session confirmation |

Phase 5 adds mutual key-based pairing and opt-in automatic access while the host application is running.
Service-managed startup remains Phase 6. The prototype uses Windows-profile CNG ECDSA P-256/SHA-256 keys
and versioned, connection-bound proof; release suitability still needs two-PC validation.

## 3. Proposed first-release scope

- Host: Windows 11, a user-started process in the interactive session.
- One controlling client and one active session per host; one selected monitor per session.
- Viewing, control, clear connection status, local session termination.
- On a connection error: explicit message and remote input stops.
- Windows lock, user sign-out and Secure Desktop stop or suspend control with a clear status; control
  never resumes automatically without checking permission.

### LAN prototype exception and reconnect policy (agreed 2026-11-28)

- The Phase 3 prototype assumes an isolated, trusted LAN. TLS for signaling and persistent device identity
  are deferred; WebRTC encryption for video and DataChannel remains enabled. This is not an internet-ready
  or unattended-access security model. Unprotected signaling permits interception and session substitution,
  including theft of a reconnect secret; the LAN assumption does not eliminate these risks.
- Initial viewing and control still require explicit host confirmation.
- On a network interruption, stop input immediately and release held keys/buttons. Retain the host-side
  permission for **5 minutes from the detected interruption**, allowing the same client to resume without
  another host confirmation only after proving possession of a session-bound reconnect secret.
  An IP address alone is not proof. Failed reconnect attempts do not extend the deadline.
- Resume is limited to the previously approved permissions and monitor; it is not a new approval or pairing.
  Bind the replacement WebRTC connection to the resumed session before accepting input or sending screen data.
- Expiry, explicit permission revocation, local disconnect, Windows lock, sign-out, or host application exit
  invalidate permission and the reconnect secret immediately. Reopening the application requires new approval.
- The five-minute window is a project policy, not a universal networking best practice.
- Protected signaling and participant authentication must be implemented before internet access.

Out of scope for the first release: unattended access, Windows service, lock screen/UAC control, several
operators or monitors at once, file transfer, clipboard sharing, audio, session recording, remote printing.
Wake-on-LAN is deferred (late phase or a separate utility).

### Phase 5 identity, pairing and automatic access (agreed 2026-11-28)

These post-first-release capabilities have a local native-WSS prototype, not two-PC acceptance or a
change to the explicit isolated Phase 3 LAN exception.

- Both native applications have a persistent key identity scoped to their installation/Windows profile.
  Store private keys protected and non-exportable in that profile; no backup/export is planned.
  Losing the key requires explicit identity reset and new pairing, not silent replacement.
- Pairing pins both public keys after local confirmation and independent fingerprint/QR verification
  through a trusted channel. An invitation starts pairing, not desktop access. Device names, IP addresses
  and broker admission tokens do not prove identity.
- Authenticate both endpoints on every new session and resume with fresh, replay-resistant proof bound
  to the identities, roles, session/attempt, permissions and negotiated WebRTC DTLS fingerprints.
  The host checks its own grants before capture/input. A changed pinned key is an explicit error.
- Pairing alone does not waive consent. Automatic access is disabled by default and explicitly enabled
  per trusted controller on the host. It works only with the host app running in an available, unlocked
  interactive session and only within the locally granted permissions/monitor.
- **Disconnect session** stops capture/input, releases held input and invalidates the session/resume
  secret, but preserves pairing and automatic permission. The native viewer stops retries; a new request
  can be accepted automatically. This action is not a ban on future connections.
- **Disable automatic access** ends current access and resume permission but preserves pairing.
  New sessions require consent until the owner explicitly enables automatic access again.
- **Forget device** ends current access/resume and removes trust and automatic permission.
  Trusted access requires new pairing; the unpaired attended flow never silently restores trust.
- Network interruption retains the five-minute window for the same identity, secret and permissions,
  with fresh connection-bound proof. Expiry ends resume, not persistent trust/automatic permission.
  Later requests are new sessions and require consent unless automatic access is enabled.
- Lock/sign-out, application exit, local termination and revocation invalidate the current session and
  its secret. No old session resumes after restart/unlock; new access must be authenticated and permitted.
  A locked/unavailable Windows session cannot accept remote control.
- HTTPS/WSS remains required. Independent pairing and endpoint proof remove reliance on the broker for
  paired-device identity, not for availability or metadata confidentiality. Private keys stay local.
- The running host registers a stable public-key identity and admitted paired controllers with the broker.
  A paired viewer can request routing without another invitation only after fresh, single-use proof of
  key ownership (two-minute challenge). Admission is separate from native endpoint authentication and
  host-owned automatic/attended permissions. Server restart loses routes; the running host registers again.
- No service, automatic startup, Windows login, lock-screen/UAC control or key migration to a service
  account is included in Phase 5. Define service/agent identity access separately before Phase 6.

## 4. Minimum security requirements (proposal)

The following requirements apply to the first internet release. Phase 3 has the explicitly limited LAN
prototype exception above; security work is not deferred beyond that boundary. The Phase 1 local spike
must not listen on the network.

- Only explicit permission on the host; no permission means denial.
- Permission is bound to a specific session and client.
- Visible active-session indicator and a local disconnect control.
- Encrypted network exchange; authentication of participants is separate from encryption.
- Session setup is protected against replay of permissions and brute force.
- On disconnect or revocation, stop input and release synthetic held keys and mouse buttons.
- Private keys stay on the owner's device; never in the repository, logs or on the server. No secrets in
  distributed browser code.
- For future device trust: explicit pairing, proof of key ownership, revocation, protected key storage. The
  host checks access rights; server decisions alone are not enough.
- Connection and error logs without screen content, input, tokens or keys.
- Do not bypass UAC, Secure Desktop or Windows privilege boundaries.

## 5. Architecture direction (provisional spike stack)

Logical roles: **Host** (capture, allowed input, session control), **Controller** (display, input capture,
connection request), **Signaling** (connection negotiation, not desktop transport), **Relay** (traffic when a
direct path is impossible).

Candidates: C#/.NET for the host, Windows Graphics Capture, SendInput, WebRTC, ASP.NET Core for signaling,
coturn for TURN. The Phase 2 spike uses SIPSorcery, software VP8 and a native .NET viewer.
The Phase 4 common foundation uses an ASP.NET Core HTTPS/WSS broker with outbound host/viewer connections.
Room creation requires a private server-owner bearer credential; separate host/viewer credentials admit
participants to a room, not to desktop access. An initial invitation expires after 15 minutes. Host
confirmation and the five-minute network-loss resume policy remain mandatory. The signaling service is
trusted with connection metadata; Phase 5 adds independent pairing and endpoint key verification. Direct plaintext
LAN mode is explicit and must never be an automatic fallback from secured signaling.
Hosting remains unselected. Provider-neutral STUN/UDP and TURN UDP/TCP configuration, room-role authenticated
one-hour coturn REST credentials and native relay-only mode have a local implementation. The TURN shared
secret remains server-side; temporary relay credentials are separate from desktop permission and cannot
be instantly revoked. Both clients fetch fresh credentials on every peer connection; provisioned connections
restart 30 seconds before expiry through the existing authenticated resume flow, with a brief interruption.
Safe diagnostics report nominated candidate types and local TURN transport, not endpoints/SDP/credentials.
TURN TLS is explicitly disabled because SIPSorcery 10.0.17 does not validate its server certificate.
Local UDP/TCP relay tests are not deployed coturn interoperability or different-NAT acceptance; those,
public STUN, long-running rotation and restrictive-network testing remain pending. See [README](README.md).
Hardware H.264 is an optional future acceleration candidate, not a current requirement; its availability
and benefit on the target host remain unverified. See the decision and deferred validation in the roadmap.
The spike stack is not yet a validated release architecture.

Connection hypothesis: outbound connections, ICE/STUN for a direct path, TURN as a fallback. TURN does not
guarantee operation in every network; restrictive outbound policies need separate tests.

If a browser client is chosen, the page can be served over HTTPS from a public project server (for example one
VPS with web client, signaling and TURN). Managed services and split hosting are still to be compared.
The home computer does not host the public page.

## 6. Open decisions

| Question | When |
|---|---|
| Controller client | Native .NET selected for the spike; browser comparison deferred |
| UI and supported Windows/.NET versions | Before extending the local spike |
| WebRTC library, codec, frame path to encoder | SIPSorcery/software VP8 for the spike; release suitability and optional hardware H.264 remain to be validated |
| VPS or managed services; cost, region, relay traffic limits | Before internet tests |
| First-release authentication, pairing, server trust model | Temporary invitation/trusted HTTPS/WSS for the first release; Phase 5 mutual pairing/key proof implemented locally, two-PC acceptance pending |
| Key storage and unattended-access protocol | CNG non-exportable Windows-profile P-256 key, explicit re-pairing after loss; opt-in automatic access in Phase 5, service lifecycle/identity access in Phase 6 |
| FPS, latency, CPU/GPU, memory targets | After spike measurements, before release acceptance |
| Behaviour on network loss, lock, user-session change | Before release acceptance |

Future unattended architecture approved by the user on 2026-11-28: a Windows service in Session 0 coordinates
access and agent lifecycle; an agent in the target interactive user session performs capture/input.
The two communicate through protected local IPC. The agent may run automatically without a visible window
or per-connection confirmation when unattended access is explicitly enabled for a trusted device.
The service does not replace the capture/input agent. Implementation remains Phase 6, outside the first
release; startup/session handling and lock screen support are not resolved by this architecture decision.

## 7. First-release acceptance

- Two computers behind NAT in different networks connect without router configuration.
- Direct path (where available) and forced relay are both verified.
- Before host confirmation the client receives no screen and cannot send input.
- Viewing, mouse and keyboard work within the selected monitor.
- Rejection, local termination, network loss and reconnect leave no allowed input or stuck keys.
- Windows limitations and errors are shown, not masked as success.
- Quality figures are measured and meet targets agreed before release.
