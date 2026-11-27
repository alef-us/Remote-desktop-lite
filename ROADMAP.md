# Remote Desktop Lite — Roadmap

Status: Proposed plan, 2026-11-27. No dates have been scheduled yet.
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
