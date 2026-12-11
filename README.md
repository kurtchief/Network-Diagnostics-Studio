# Network Diagnostics Studio

Network Diagnostics Studio is a local-first Windows network monitor and incident investigation tool. Its shared engine runs on .NET 10 and keeps device-specific integrations optional. No telemetry is sent to a cloud service.

## Current state

The product is under active development. See [docs/PROGRESS.md](docs/PROGRESS.md) for milestone evidence and known validation limits. Simulated observations are labeled as simulated throughout the app and reports.

## Development setup

- .NET 10 SDK (the repository was scaffolded with 10.0.404; use the latest supported servicing release).
- Windows 10/11 for the WPF desktop and Windows service packaging.
- Git and PowerShell 7 are recommended.

Build and run the cross-platform test harness:

```powershell
dotnet restore NetworkDiagnosticsStudio.slnx
dotnet build NetworkDiagnosticsStudio.slnx --configuration Release
dotnet run --project tests/Nds.Tests/Nds.Tests.csproj --configuration Release
```

Run the desktop app on Windows:

```powershell
dotnet run --project src/Nds.Desktop/Nds.Desktop.csproj
```

The desktop database defaults to `%LOCALAPPDATA%\NetworkDiagnosticsStudio\studio.db`. Use `--db <path>` to choose a test or portable database location. The optional Windows monitoring service is configured through a local JSON file and certificates in the Windows certificate store. Start with [docs/AGENTS-AND-SYNC.md](docs/AGENTS-AND-SYNC.md); its controller and agent commands require an operator-managed certificate chain and explicit agent enrollment.

The dashboard's **Tools** dialog offers current Wi-Fi status, authorized private-subnet TCP checks, an optional operator-installed iPerf3 client, and a short Windows pktmon capture. Each network action needs explicit authorization; limits, privileges, and packet-data handling are documented in [docs/DIAGNOSTICS.md](docs/DIAGNOSTICS.md).

## Design and security

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), [docs/DESKTOP.md](docs/DESKTOP.md), [docs/DISCOVERY.md](docs/DISCOVERY.md), [docs/DIAGNOSTICS.md](docs/DIAGNOSTICS.md), [docs/AGENTS-AND-SYNC.md](docs/AGENTS-AND-SYNC.md), [docs/PROBES.md](docs/PROBES.md), [docs/INCIDENTS.md](docs/INCIDENTS.md), [docs/SECURITY.md](docs/SECURITY.md), [UniFi integration limits](docs/UNIFI.md), [Hitron HT-EM4 limits](docs/HITRON.md), and the architecture decisions in [docs/adr](docs/adr/). Network scanning, packet capture, and performance testing are opt-in and scope-limited. UniFi and MoCA device details are only shown when capability checks or user configuration provide evidence.

## Build outputs

CI publishes an unsigned self-contained Windows installer and portable ZIP, with a SHA-256 manifest and third-party notices. Tagging a commit with the version in `src/Nds.Desktop/Nds.Desktop.csproj` (for example, `v0.1.0`) runs the release workflow and creates a GitHub Release. See [release and installation instructions](docs/RELEASE.md) for verification, install, uninstall, update, and signing details. Signing is intentionally left to an operator-owned certificate; unsigned builds are never represented as signed.

Dependency and license references are in [third-party notices](docs/THIRD-PARTY-NOTICES.md). The portable ZIP and installer both include a text notice.
