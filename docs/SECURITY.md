# Security and privacy

- Monitoring and storage are local by default; there is no product telemetry or cloud account requirement.
- Remote agent traffic must use TLS with normal certificate validation and agent authentication. Do not disable certificate validation in production.
- Store device credentials using Windows Credential Manager/DPAPI in the desktop deployment. Never place secrets in config files, command-line logs, tests, fixtures, or reports.
- Scanning must be opt-in, limited to an explicitly authorized local CIDR, and capped by address count and concurrency. Do not run external port scans.
- Packet capture and iPerf3 stay disabled unless the operator explicitly starts them. Show privilege and traffic-impact requirements.
- Use argument lists rather than shell-concatenated process commands. Bound process duration and captured output.
- Diagnostics and logs should avoid payload capture and redact credentials. Retention and database backup limits are configurable.
- Release builds are unsigned unless the release workflow is configured with an organization-controlled signing process.
