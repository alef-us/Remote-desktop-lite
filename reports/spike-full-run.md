# Spike report: screen capture and input

- Date: 2026-11-28 01:47:45
- OS: Microsoft Windows NT 10.0.26100.0; .NET 10.0.15
- Monitor: \\.\DISPLAY9 [primary]  1920x1080 @ 0,0

## Checks

| Check | Status | Details |
|---|---|---|
| Start capture | PASS | \\.\DISPLAY9 [primary]  1920x1080 @ 0,0 |
| Frames arrive | PASS | frames in 3 s: 76 |
| Input closed: nothing is sent | PASS | move=Denied, down=Denied, key=Denied, cursor 1446,777 -> 1446,777, held=0 |
| Mouse move into test window | PASS | target={X=960,Y=577}, cursor=960,577, window received {X=252,Y=135}, expected {X=252,Y=135} |
| Mouse button: Left | PASS | down=[Left], up=[Left] |
| Mouse button: Right | PASS | down=[Right], up=[Right] |
| Mouse button: Middle | PASS | down=[Middle], up=[Middle] |
| Mouse wheel | PASS | deltas=[120,120,-120,-120] |
| Keys and Shift (typed text) | PASS | received 'aB', expected 'aB' |
| Ctrl+A combination | PASS | received 'b', expected 'b' |
| Extended key (arrow) | PASS | KeyDown=[Left] |
| Edges and centre of the selected monitor (cursor readback) | PASS | bounds={X=0,Y=0,Width=1920,Height=1080}, tolerance ±1 px |
| Viewer -> monitor coordinate mapping | PASS | viewer {Width=800, Height=450} -> centre {X=960,Y=540}, outside image -> no input, cursor=960,540 |
| Revoking permission releases held Shift and mouse button | PASS | before revoke: held state=True; after: held=0, Shift=False, LButton=False |
| DPI of the selected monitor (info) | PASS | 96 DPI (100%); process is PerMonitorV2 |
| Different DPI / resolution change | not verified | Requires changing display settings manually; not run automatically. |
| Monitor offset in the virtual desktop | not verified | Only one monitor is available. |
| Windows lock, Secure Desktop/UAC, elevated windows (UIPI) | not verified | Manual check only; no bypass is intended. |
| Soak run | PASS | 600 s, 10896 frames |
| Start/stop cycles | PASS | 10/10 |

## Start/stop cycles

10 of 10 succeeded. No crashes.

## Soak run (local metrics, not remote-session latency)

- Duration: 600 s; frames: 10896; average FPS: 18.2; replaced by a newer frame: 4
- Frame age before preview paint: average 16.6 ms, maximum 216.9 ms
- Process CPU (average over all cores): 4.3%
- Memory (working set): start 121 MB, end 123 MB, peak 132 MB
- GPU: not measured.
