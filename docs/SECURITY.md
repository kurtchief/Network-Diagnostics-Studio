# Security and privacy

- Monitoring and storage are local by default; there is no product telemetry or cloud account requirement.
- Remote agent traffic must use TLS with normal certificate validation and agent authentication. Do not disable certificate validation in production.
- Controller enrollment is explicit: a client certificate must chain to a trust anchor accepted by the controller and its thumbprint and agent ID must match a trusted database record. Protect certificate private keys, controller databases, and agent configuration with OS ACLs; the config contains no private key or password.
- Bind the controller only to an operator-controlled interface, restrict its firewall rule to authorized agent subnets, and protect the HTTPS private key. The default listener address is `0.0.0.0`; it is not a reason to expose the controller to the public internet.
- Service deployment uses an OS service identity. Grant that identity read access to the client certificate private key and write access only to its local database/config directories. Use the machine certificate store for a service identity and verify the trust chain and certificate usage before enrollment.
- Store device credentials using Windows Credential Manager/DPAPI in the desktop deployment. Never place secrets in config files, command-line logs, tests, fixtures, or reports.
- The UniFi Network API key is stored in the current Windows user's Credential Manager and is never written to SQLite. Client inventory snapshots contain names, IP addresses, and MAC addresses; saving them requires an explicit, unchecked-by-default option.
- HT-EM4 availability checks are limited to a user-configured local management root. They send unauthenticated GET requests, do not follow redirects or use system proxies, and do not store response bodies or credentials. Repeating the check is opt-in, lasts only while the integration dialog is open, and runs every five minutes.
- Scanning must be opt-in, limited to an explicitly authorized local CIDR, and capped by address count and concurrency. Do not run external port scans.
- Packet capture and iPerf3 stay disabled unless the operator explicitly starts them. Show privilege and traffic-impact requirements.
- Use argument lists rather than shell-concatenated process commands. Bound process duration and captured output.
- Diagnostics and logs should avoid payload capture and redact credentials. Retention and database backup limits are configurable.
- Release builds are unsigned unless the release workflow is configured with an organization-controlled signing process.

