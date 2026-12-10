# Windows desktop guide

## Start and configure

Run `src/Nds.Desktop/Nds.Desktop.csproj` on Windows with the .NET 10 desktop runtime. The executable product identity is **Network Diagnostics Studio** (`NetworkDiagnosticsStudio.exe`). By default, data is stored at `%LOCALAPPDATA%\NetworkDiagnosticsStudio\studio.db`; pass `--db <path>` for an isolated test or portable database.

The app opens paused with no targets, so it sends no probes until the operator adds targets and selects **Start**. Add an ICMP, DNS, TCP, or HTTPS target and choose the role that describes its evidence. Configure multiple independent public IPs and HTTPS endpoints when you need WAN-path correlation. The target list is stored locally; interval and timeout controls use safe in-app defaults. There is no credential field in a probe target.

## Dashboard and controls

- Start and pause monitoring from the header or system tray.
- The overview shows recent success rate, average successful latency, a 60-point latency trend, incident list and timestamped recent probe rows.
- Open an incident to review its heuristic segment, confidence, source, timestamps, duration, support and contrary evidence, impacted targets and before/during/after sample context.
- Switch between dark and light themes with the theme control. Minimize to the system tray to keep monitoring active; choose Exit to stop monitoring and close the app.
- Stop monitoring before removing targets. All network checks require an explicit start action.

## Accessibility and display

WPF uses device-independent layout units, vector rendering, and the Windows Per-Monitor V2 high-DPI mode. The process requests the caller's privileges (`asInvoker`); it does not ask for elevation. Buttons and tables retain keyboard focus support, and the latency chart exposes an automation name. Verify screen-reader narration, contrast, scaling at 100–200%, and minimize/restore behavior on the target Windows build before release.

## Manual verification checklist

1. Launch the desktop executable and confirm the title is Network Diagnostics Studio and the empty state is paused with zero targets.
2. Add a DNS target for `localhost`; start monitoring and confirm timestamped samples appear and the local database file grows.
3. Add an HTTPS target for an operator-approved endpoint, start and stop monitoring, then confirm the pause state and that no more samples arrive.
4. Add several simulated observations through the deterministic test harness and inspect incident evidence, contrary evidence, simulation label and context phases.
5. Switch between light/dark themes, navigate tabs, resize the window, minimize to tray, restore it, and exit from the tray menu.
6. Verify with keyboard only and a screen reader; check 100%, 150%, and 200% display scaling.

Builds and view-model tests are automated in CI. The exact executable `C:\Source\GIT\Network-Diagnostics-Studio\src\Nds.Desktop\bin\Release\net10.0-windows\NetworkDiagnosticsStudio.exe` was launched as process 55864 with a nonzero main-window handle and title `Network Diagnostics Studio`; it remained running after the startup check and created an isolated temporary SQLite database. The process name and assembly name are `NetworkDiagnosticsStudio`; product name, file description, and company metadata are `Network Diagnostics Studio`. The .NET runtime configuration and `Microsoft.Extensions.Hosting.Abstractions.dll` were present alongside the executable. The app opened without a runtime dependency error on the installed .NET 10 Windows Desktop runtime. The verified process was stopped by its exact PID after the check.

Interactive visual inspection is pending. Computer Use resolved the launch permission request to unrelated LocalNote AI despite the executable's product identity and exact path. The helper cannot currently be trusted to target only this process and window, so visual QA is skipped until its app resolution can be corrected. No LocalNote AI window, settings, files, or resources were opened or modified. The repository and isolated Network Diagnostics Studio test databases were the only resources used for this verification.
