# Changelog

## Unreleased

- Added a user-scope NSIS installer alongside the self-contained portable ZIP, with a pinned/checksummed compiler download, package SHA-256 manifest, third-party notices, and version-checked tag release workflow. Packages remain unsigned and updates remain manual.
- Added the Tools dialog with current Wi-Fi status analysis, private-subnet TCP checks, a one-stream capped iPerf3 client, and a Windows pktmon trace that requires existing elevation and confirms capture state before use. Advanced actions are manual and use bounded fixture seams; capture output is not imported or persisted by the app.
- Added an HT-EM4 management-page availability check with local-address validation, unauthenticated GET only, disabled redirects/proxy, a 3-second default timeout, a bounded response, and opt-in five-minute checks while the dialog is open. Telemetry parsing and health inference remain manual because Hitron publishes no machine-readable schema.
- Added an optional, local-only UniFi Network Integration API connection using documented GET endpoints, bounded pagination/throttling, explicit error mapping, and Windows Credential Manager storage. Device/client inventory snapshots are opt-in. General event feeds remain unsupported because no suitable documented read endpoint was verified.
- Added the Windows service-capable distributed agent, certificate-authenticated HTTPS controller, explicit enrollment/revocation, bounded durable outbox, retry/replay deduplication, clock alignment, cross-agent incident correlation, and desktop agent management.
- Added M7 validation and operator/security guidance for certificate provisioning, service deployment, offline sync, and controller firewall scope.
- Added bounded incident-triggered network/Wi-Fi snapshots, ICMP TTL tracing, system-versus-configured-resolver comparisons, persisted diagnostic results, and CSV/JSON/HTML/PDF incident exports with evidence, uncertainty, samples, suggestions, and topology context.
- Hardened CSV exports against spreadsheet formula execution and documented provider limits, unsupported cases, report formats, and pending hardware/viewer validation.
- Added the WPF monitoring dashboard with persistent targets, live probe history, incident views, theme switching, tray controls, and desktop view-model coverage.
- Set the desktop executable's assembly, product, file-description, version, manifest, and high-DPI metadata to Network Diagnostics Studio.
- Added local adapter, route, gateway, DNS and neighbor inventory, operator-confirmed bounded ICMP subnet discovery, user-supplied OUI lookup, and editable persisted topology.
- Migrated device storage through schema version 3 with explicit manual, discovery, or imported/unknown source attribution.
- Started the .NET 10 local-first network diagnostics application and resumable milestone tracker.
