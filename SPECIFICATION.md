# Remote Desktop Lite — Specification

Status: working draft for agreement; Phase 1 is conditionally accepted and a Phase 2 loopback prototype works.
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

For unattended access a private key is planned. Pairing, key format, an extra password, certificates and
session tokens are not decided yet.

## 3. Proposed first-release scope

- Host: Windows 11, a user-started process in the interactive session.
- One controlling client and one active session per host; one selected monitor per session.
- Viewing, control, clear connection status, local session termination.
- On a connection error: explicit message and remote input stops.
- Windows lock, user sign-out and Secure Desktop stop or suspend control with a clear status; control
  never resumes automatically without checking permission.

Out of scope for the first release: unattended access, Windows service, lock screen/UAC control, several
operators or monitors at once, file transfer, clipboard sharing, audio, session recording, remote printing.
Wake-on-LAN is deferred (late phase or a separate utility).

## 4. Minimum security requirements (proposal)

Security is introduced before the first network control, not as a final add-on. The local spike must not listen
on the network.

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
| First-release authentication, pairing, server trust model | Before first network control |
| Key storage and unattended-access protocol | Before trusted devices |
| FPS, latency, CPU/GPU, memory targets | After spike measurements, before release acceptance |
| Behaviour on network loss, lock, user-session change | Before release acceptance |

A Windows service is not chosen: it runs in Session 0 and does not replace a capture/input process in the
interactive user session.

## 7. First-release acceptance

- Two computers behind NAT in different networks connect without router configuration.
- Direct path (where available) and forced relay are both verified.
- Before host confirmation the client receives no screen and cannot send input.
- Viewing, mouse and keyboard work within the selected monitor.
- Rejection, local termination, network loss and reconnect leave no allowed input or stuck keys.
- Windows limitations and errors are shown, not masked as success.
- Quality figures are measured and meet targets agreed before release.
