# Distributed agents and synchronization

M7 adds a Windows service/console agent and an HTTPS controller. Each agent runs the same bounded probe scheduler as the desktop, writes every observation and its upload batch together to a local SQLite transaction, then retries delivery until acknowledged. The controller is optional; an agent can continue collecting locally while the controller is unavailable.

## Trust and network boundary

- The controller listener uses HTTPS and requires a client certificate at the TLS handshake. Production validation uses the operating system's normal certificate-chain validation and revocation checks. The request is then accepted only when the certificate thumbprint and agent ID match an enrolled controller database record whose status is `trusted` or `connected`.
- The agent validates the controller's server certificate chain and host name using Windows/.NET defaults. It does not use a proxy for controller traffic. Do not disable chain, hostname, or revocation validation.
- Use an operator-managed CA or existing enterprise PKI. The controller certificate needs a DNS/IP subject alternative name for the address agents use and the Server Authentication EKU. Each agent needs a unique Client Authentication certificate with a private key. Install the appropriate issuing roots/intermediates on the controller and agent machines. Do not copy private keys between agents.
- The controller defaults to `0.0.0.0:8443`; select a trusted LAN address with `--bind` when practical and allow the port only from authorized agent addresses in the host/network firewall. Do not publish it to the public internet. The health endpoint is also protected by the listener's required client-certificate TLS handshake.
- `trust-agent` writes an enrollment to the controller's SQLite database. The WPF Agents tab can manage trust only when the desktop opens the same database. Removing an agent removes its trust record but retains historical telemetry. Back up and ACL-protect this database.
- `AgentControllerServer.StartForTestsAsync` permits a test-only certificate-validation callback and is internal to the test assembly. The production CLI has no certificate-validation bypass.

## Provision certificates

Place the controller certificate and private key in `LocalMachine\My` on the controller host. Place each agent certificate and private key in `LocalMachine\My` on its service host. The service identity must have read permission for its client private key. The issuing root must be trusted on both sides; install the agent issuer chain on the controller and the server issuer chain on every agent. Confirm the certificate thumbprints and usages locally:

```powershell
Get-ChildItem Cert:\LocalMachine\My |
  Select-Object Subject, Thumbprint, NotAfter, HasPrivateKey, EnhancedKeyUsageList
```

The commands below accept thumbprints, never private-key contents. Do not put passwords or private keys in configuration, command arguments, test fixtures, or logs.

## Start a controller

Publish the agent host for the target Windows architecture, install the server certificate, and start the controller with the same database path the desktop will use:

```powershell
dotnet publish src/Nds.Agent/Nds.Agent.csproj -c Release -r win-x64 --self-contained true -o publish\agent-win-x64
.\publish\agent-win-x64\Nds.Agent.exe serve-controller `
  --database "$env:ProgramData\NetworkDiagnosticsStudio\studio.db" `
  --server-cert-thumbprint <server-certificate-thumbprint> `
  --certificate-store LocalMachine --bind 192.0.2.10 --port 8443
```

The example address is documentation-only; substitute a controller address on the authorized network. Keep the controller running in a supervised process or an operator-managed service. The current CLI hosts the controller in the foreground; it does not install a controller Windows service.

## Enroll and install an agent

First create its local configuration template. This generates a stable agent ID and contains no secrets. The generated file intentionally has an empty target list; edit it to include only destinations the network owner authorizes:

```powershell
.\publish\agent-win-x64\Nds.Agent.exe init-agent `
  --controller https://controller.example:8443 `
  --client-cert-thumbprint <agent-certificate-thumbprint> `
  --certificate-store LocalMachine --name "Office wired monitor" `
  --connection-type wired --topology-segment "office-wired"
```

By default the template and database are under `%ProgramData%\NetworkDiagnosticsStudio`. Configure at least one target before starting the agent. The JSON accepts named values such as `"kind": "icmp"`, `"role": "gateway"`, and `"kind": "https"`; target kinds are `icmp`, `dns`, `tcp`, and `https`. Keep the target list between 1 and 128 entries. Optional `accessPointId` and `topologySegment` values help distinguish client Wi-Fi and MoCA/AP paths; they are operator-provided profile data, not discovered device claims.

On the controller, explicitly trust the generated ID and that agent's client-certificate thumbprint:

```powershell
Nds.Agent.exe trust-agent --database "$env:ProgramData\NetworkDiagnosticsStudio\studio.db" `
  --id <generated-agent-id> --name "Office wired monitor" `
  --client-cert-thumbprint <agent-certificate-thumbprint> `
  --connection-type wired --topology-segment "office-wired"
```

The Agent project output is `Nds.Agent.exe` when published for Windows. For a service deployment, protect the configuration and database directories with NTFS ACLs, grant the service identity access to the certificate private key, and use the machine certificate store. Install from an elevated PowerShell session after reviewing the executable/config paths:

```powershell
$exe = 'C:\Program Files\Network Diagnostics Studio Agent\Nds.Agent.exe'
$config = "$env:ProgramData\NetworkDiagnosticsStudio\agent.json"
$binaryPath = '"' + $exe + '" run-agent --config "' + $config + '"'
New-Service -Name 'NetworkDiagnosticsStudioAgent' `
  -DisplayName 'Network Diagnostics Studio Agent' `
  -BinaryPathName $binaryPath -StartupType Automatic
Start-Service NetworkDiagnosticsStudioAgent
```

The process also runs in a console for development with `Nds.Agent.exe run-agent --config <path>`. Stop/remove the service using standard Windows service administration. No service installation is performed by the application or its build.

## Durability, limits, and clock alignment

- Agent monitoring batches up to 32 samples and flushes at least every two seconds or during graceful shutdown. A crash can lose only samples not yet committed; committed samples and their upload batch are atomic in the local SQLite database.
- The outbox defaults to 100,000 batches and is configurable up to 1,000,000. At the limit, the agent stops accepting another batch rather than deleting undelivered data. Each transmission contains at most 500 samples; the controller caps request bodies at 2 MiB and concurrent connections at 64.
- Failed uploads remain queued with exponential retry delays from 2 to 256 seconds. A stable batch GUID and controller uniqueness constraint make repeated delivery idempotent. The agent deletes the local outbox row only after a positive acknowledgement.
- The first acknowledgement estimates clock skew from the controller time and the agent request/response midpoint. The estimate is persisted locally and sent with later batches. The controller stores both skew-adjusted timestamps and the raw agent-reported timestamp. This is an approximate offset, not a precision time service; configure host time synchronization as well.
- The controller stores a received batch before running incident analysis and marks it analyzed afterward. On controller restart or duplicate replay, unfinished analysis is retried. Correlation uses persisted recent samples from all agents and each trusted agent's configured link/AP/segment profile.
- Controller and desktop must point to the same database file to show synchronized telemetry in the desktop. A single local SQLite file is not intended as a multi-host network share.

## Verification and hardware limits

The automated integration suite creates isolated test certificates and loopback endpoints, then verifies controller downtime, local outbox persistence/restart, mutually authenticated TLS, certificate-to-agent identity checks, replay/deduplication, clock adjustment, worker batching, and cross-agent MoCA-segment inference. The test-only certificate callback is not part of production configuration. Run on Windows with:

```powershell
dotnet build NetworkDiagnosticsStudio.slnx -c Release
dotnet run --project tests/Nds.Tests/Nds.Tests.csproj -c Release
```

Before production use, validate certificate-chain trust, private-key ACLs, firewall scope, service recovery behavior, and telemetry with the intended Windows account and network. Real multi-host timing, Wi-Fi/AP profile accuracy, and hardware outage correlation are not established by loopback tests.
