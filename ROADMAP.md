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

The phases follow their dependency order. Access security, storage of required
secrets, visible status, and error handling are included in the relevant phase
rather than deferred until Phase 7.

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
- Deferred: hardware H.264 encoding (Media Foundation / NVENC) and native libwebrtc. No maintained .NET
  wrapper for libwebrtc on Windows exists, so a self-build would be needed. Evaluate only if software
  encoding is insufficient (CPU, quality, latency).

Progress (project `src/RemoteDesktop.Transport`, run `RemoteDesktop.Transport.exe host` and `... viewer`):
- Working loopback: Phase 1 capture -> VP8 (libvpx via SIPSorceryMedia.Encoders 10.0.4) -> SIPSorcery WebRTC -> native
  WinForms viewer, 1920x1080, two local processes, TCP signaling.
- First numbers (software VP8, debug build, loopback): ~13 FPS limited by encoding at ~35-40 ms/frame on one thread;
  host CPU 8-12% of all cores; the viewer decodes ~13 FPS. Not yet measured: end-to-end latency, bitrate, quality.
- Note: `SIPSorceryMedia.Encoders` 0.0.13 is binary-incompatible with SIPSorcery 10.x (different VideoCodecsEnum
  values, missing converter methods); use 10.0.4.

### 3. Attended access over LAN

Add the input channel, session establishment, participant verification, host confirmation, an active-session
indicator and disconnect. A LAN is not trusted automatically. Verify two PCs, viewer coordinates, network loss
and revocation of permission.

### 4. Internet and NAT

Choose hosting and deploy signaling/STUN/TURN (and the web page over HTTPS for a browser client). Test different
networks, direct and forced-relay paths, available TURN protocols and traffic cost. Run first-release
acceptance from the specification.

### 5. Device identity and pairing

Define the trust model and protocol, protected key storage, pairing confirmation, proof of private-key
ownership, replay protection and device revocation. Choose certificate/token formats only when needed.

### 6. Unattended access

Enable only by explicit owner configuration and only for trusted devices. Decide startup after reboot and
interaction with user sessions: possibly a service for coordination plus an interactive agent with protected
IPC; a Session 0 service cannot capture the desktop itself. Lock screen and Secure Desktop support is not implied.

### 7. Operations and improvements

Installation, secure updates, audit, key rotation, error recovery. Optimize bitrate, resolution and encoding
based on measurements. Basic logging and error handling must appear earlier.

### Later: Wake-on-LAN

Verify adapter power, PC settings and a magic-packet delivery host in the home network. Signaling/TURN alone
does not wake a PC.
