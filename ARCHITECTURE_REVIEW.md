# Remote Desktop Lite — Architecture and Roadmap Review

Date: 2026-12-01. Scope: [roadmap](ROADMAP.md), [specification](SPECIFICATION.md) and the current
implementation state (phases 1–5 merged into `main`, Phase 4 ICE/TURN work in progress).
This is a review, not an approved decision. Items marked **verify** are hypotheses that need a short check
before they change the plan.

## 1. Summary

The phase order and security boundaries are well reasoned and documented. The main problem is not a single
wrong choice but **accumulated unvalidated layers**: phases 3, 4 and 5 are implemented locally, yet no
two-PC session, no internet/NAT session and no end-to-end latency measurement exists. Every new phase builds
on assumptions (SIPSorcery transport, VP8 throughput, WGC capture, custom handshake) that have not been
exercised in the real target conditions. The most rational next step is a validation checkpoint, not Phase 6.

Priority recommendations:

1. Stop adding features until one real internet session works (two PCs, different NATs, TURN fallback).
2. Run a time-boxed "build vs. reuse" check (Section 3) before investing in Phase 6.
3. Measure the media pipeline and verify SIPSorcery congestion control before tuning codecs.
4. Decide the capture API for Phase 6 (WGC vs. Desktop Duplication) before designing the service/agent.
5. Get an independent review of the custom device-authentication protocol, or replace it with a simpler
   design based on persistent DTLS certificates.

## 2. Errors and weak points

| # | Finding | Impact | Recommendation |
|---|---|---|---|
| E1 | Acceptance debt grows phase by phase: Phase 1 DPI/lock/UAC, Phase 2 latency/quality, Phase 3 two-PC LAN, Phase 4 NAT/TURN/deployment, Phase 5 two-PC pairing are all pending | Late discovery of a fundamental issue forces rework across several phases | Introduce a hard gate: no Phase 6 work until a two-PC internet session passes the first-release acceptance list |
| E2 | Phase 5 (pairing, automatic access) was implemented before the first release (Phase 4) was accepted | Most security code is untested in the environment it was designed for | Treat phases 3–5 as one "first internet release" milestone and accept them together |
| E3 | No numeric targets for FPS, latency, bitrate | "Good enough" cannot be decided; codec/library decisions stay open indefinitely | Agree targets now (for example: ≥ 20–30 FPS at 1080p, ≤ 150 ms glass-to-glass on LAN, ≤ 3–5 Mbit/s) |
| E4 | Measured ~13 FPS at 1080p with software VP8 on loopback; encode-and-send ~35–40 ms/frame | Over the internet the result will likely be worse; text readability unknown | Profile in Release; consider downscaling and VP8 real-time settings before codec changes |
| E5 | Congestion control / adaptive bitrate in SIPSorcery is not verified (**verify**: TWCC/REMB/GCC support and how the encoder bitrate reacts) | Over TURN or a weak uplink a fixed-bitrate stream causes growing latency and freezes | Test with network throttling; if absent, implement a simple RTCP-feedback-driven bitrate/FPS controller or reconsider the stack (Section 4) |
| E6 | TURN transport support in SIPSorcery (UDP / TCP / TLS on 443) is not verified | Restrictive networks (corporate, hotel) often allow only TCP/TLS 443 | Already planned in Phase 4 step 4; make it a blocking check before choosing a TURN provider |
| E7 | Capture path is not zero-copy (GPU → CPU bitmap readback → conversion → encoder) | CPU cost and latency; blocks hardware encoding later | Acceptable for the spike; design a GPU texture → NV12 → encoder path only if measurements require it |
| E8 | Custom signed handshake (canonical transcripts, signed SDP/activation) is a hand-designed security protocol | Subtle protocol errors are common in custom designs even with correct primitives | Independent review; consider the alternative in Section 4.4 |
| E9 | Direct LAN mode (unauthenticated, plaintext signaling) remains in the code base next to the secure mode | Accidental use or downgrade outside an isolated LAN | Remove or compile out direct LAN mode before any public build; keep it only as a test harness |
| E10 | `RemoteDesktop.Transport` holds host, viewer, UI, identity, signaling client and media in one executable | Phase 6 needs a separate service and agent; hard to split later | Split into `Core` (protocol/session), `Host.Agent`, `Viewer` and later `Host.Service` before Phase 6 |
| E11 | No CI | Regressions are found only when someone runs tests locally | Add a GitHub Actions Windows workflow: build + non-UI tests on every PR; enable branch protection on `main` |
| E12 | Documentation mixes plan, decisions, status and progress logs; Russian copies (`*_ru.md`) can drift from English | Roadmap is already ~30 KB and hard to read | Keep the roadmap short (plan + status); move decisions into ADRs (`docs/adr/`); mark Russian copies as non-normative |
| E13 | Phase 1 note says the WGC yellow border "cannot be disabled"; the project targets `windows10.0.19041` (**verify**: `GraphicsCaptureSession.IsBorderRequired` on Windows 11 with `GraphicsCaptureAccess.RequestAccessAsync`, newer TFM) | Visible border on the host during unattended sessions | Check with a Windows 11 TFM; otherwise accept or switch capture API (Section 4.2) |
| E14 | Signaling routes and rooms are memory-only on one instance | Host must re-register after server restart; fine for personal use | Accept for now; document as a known limitation, no database needed |

## 3. Strategic alternative: build vs. reuse (check first)

The roadmap does not record a comparison with existing solutions. For a personal two-PC use case several
mature options exist; a one-hour evaluation can save multiple phases:

| Option | What it covers | Trade-off |
|---|---|---|
| Tailscale (or plain WireGuard) + Windows RDP | NAT traversal, relay (DERP), device identity, encryption, unattended access, lock screen/UAC | Windows **Home** cannot be an RDP host; RDP creates a separate session rather than mirroring the console |
| Tailscale + this project without signaling/TURN | Replace Phase 4 broker, TURN and much of Phase 5 identity with the mesh network; keep own capture/encode/input | Dependency on Tailscale; still need own app authorization on the host |
| RustDesk (self-hosted `hbbs`/`hbbr`) | Full remote desktop, NAT traversal, relay, unattended, lock-screen capture | Not own code; Rust code base; customization is harder |
| MeshCentral, Apache Guacamole | Web-based management/remote access | Heavier, server-centric |

If the goal is **learning and owning the full stack**, continue the current plan. If the goal is **a working
tool soon**, Tailscale + RDP or RustDesk solves R-01…R-05 immediately. The decision should be written down.

A middle path worth trying: run the existing host/viewer **over Tailscale** for real two-PC tests now.
This removes NAT/TURN from the critical path and validates capture, codec, input and UX early, while
Phase 4 hosting is still undecided.

## 4. Points where another path should be tried

### 4.1 WebRTC library (host and viewer)

- Current: SIPSorcery (pure .NET) + libvpx VP8 via `SIPSorceryMedia.Encoders`.
- Risks: congestion control and TURN transports unverified (E5, E6); a single primary maintainer;
  hardware codec integration is manual.
- Alternatives to evaluate if E5/E6 fail:
  - **Pion (Go)** or **webrtc-rs (Rust)** for the host media/transport part, with C# kept for UI/capture via
    a local process boundary. Pion is mature and supports TURN over TCP/TLS and interceptors for congestion
    control.
  - **Browser viewer** (Chrome/Edge WebRTC stack) as the controller: proven congestion control, hardware
    decode and jitter buffer for free; the host remains .NET. Phase 2 deferred this comparison — it should
    be run before optimizing the native viewer.
  - Native libwebrtc remains the reference implementation but has no maintained .NET wrapper; not recommended
    for this project size.
- Not recommended: custom QUIC/UDP transport (`System.Net.Quic`) — NAT traversal and relay would have to be
  re-implemented.

### 4.2 Screen capture

- Current: Windows Graphics Capture (WGC).
- Alternative: **DXGI Desktop Duplication API** — provides dirty/move rectangles (useful for encoding
  efficiency), no capture border, and is the API typically used by remote-desktop tools. A process running
  as SYSTEM in the user session can attach to the Winlogon/Secure desktop, which is the known path to
  lock-screen and UAC visibility (**verify** against current Windows 11 behaviour and policy).
- This matters for Phase 6: if lock-screen/UAC support is ever wanted, the agent design (user-token agent
  vs. SYSTEM agent in the user session) depends on the capture API. Decide before designing the service.

### 4.3 Codec

- Keep VP8 until targets exist (E3). For screen content at 1080p, the cheapest gains are usually resolution
  scaling, frame-rate capping on static screens and encoder real-time settings, not a codec change.
- Next candidates in order: H.264 via Media Foundation (hardware where available) → VP9/AV1 screen-content
  modes only if the viewer and library support them.

### 4.4 Device authentication protocol

- Current: application-level signed transcripts bound to SDP and DTLS fingerprints.
- Simpler alternative: use a **persistent DTLS certificate per device** as the identity. WebRTC already
  authenticates the DTLS handshake against the fingerprint in the SDP; pinning the peer's certificate
  fingerprint after pairing gives mutual key authentication with no custom signature protocol.
  Remaining work: protect the certificate key (**verify** whether SIPSorcery accepts a CNG/non-exportable key
  or requires an exportable BouncyCastle key) and authenticate the SDP exchange enough to prevent
  fingerprint substitution before pairing.
- If the current protocol stays, document it as a formal message sequence and have it reviewed.

### 4.5 Phase 6 service/agent

- The approved Session 0 service + user-session agent is the standard pattern; keep it.
- Before coding, decide: agent runs with the user token (simpler, no lock screen) or as SYSTEM in the user
  session (lock screen/UAC possible, larger security responsibility). See 4.2.
- Key access: the Phase 5 identity is per Windows profile; the service will need its own machine-scoped
  identity (CNG machine key or TPM-backed key) — plan re-pairing, not migration.
- IPC: named pipes with an explicit ACL (service ↔ specific session agent), with message size limits.

### 4.6 Hosting and signaling

- The ASP.NET Core broker is a reasonable choice. A managed TURN (Cloudflare) + small VPS keeps operations
  minimal; self-hosted coturn gives control. Both are fine; the blocking unknown is SIPSorcery TURN
  transport support (E6), not the provider.
- Consider Tailscale for development tests (Section 3) to decouple app validation from hosting.

### 4.7 UI framework

- WinForms is adequate for a spike. For the viewer, GPU rendering (Direct3D/Direct2D swap chain) will be
  needed at higher FPS/resolutions; WinForms can host it. A switch to WPF/WinUI is not required.

## 5. Suggested revised sequence

1. Finish and commit the in-progress ICE/STUN/TURN configuration (Phase 4 step 3).
2. Validation checkpoint (first internet release):
   - two PCs over LAN and over Tailscale (or a deployed TURN) — capture, input, consent, resume, pairing;
   - measure FPS, latency, bitrate; agree targets;
   - verify SIPSorcery congestion behaviour and TURN UDP/TCP/TLS.
3. Decide: keep SIPSorcery native viewer, or move the viewer to the browser / transport to Pion.
4. Choose hosting, deploy, run different-NAT and forced-relay acceptance.
5. Code-base split (E10), CI (E11), remove direct LAN mode from release builds (E9).
6. Capture API and agent privilege decision (4.2, 4.5), then Phase 6.
7. Performance work (hardware H.264, zero-copy) driven only by measurements.
