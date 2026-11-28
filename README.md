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
