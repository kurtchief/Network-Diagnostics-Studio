# Architecture

The solution separates platform-neutral monitoring and analysis from Windows UI and optional vendor adapters:

- `Nds.Core`: domain records, interfaces, validation, incident analysis, and configuration contracts.
- `Nds.Probes`: ICMP, DNS, TCP, and HTTPS implementations plus bounded scheduling.
- `Nds.Storage`: versioned SQLite schema (currently version 5), retention, and durable event/incident/device/agent persistence.
- `Nds.Diagnostics`: local adapter/route/neighbor inventory, explicitly bounded subnet discovery, and report exporters.
- `Nds.Integrations`: opt-in UniFi and Hitron capability adapters. UniFi uses documented local Network Integration API GET requests only; interface definitions are not treated as live health and private endpoints are not used. Hitron checks only the configured local management-page root without authentication and reports reachability; machine telemetry remains manual because no public API or HTML schema is documented.
- `Nds.Agent`: Windows service/console agent, HTTPS mutual-TLS controller, and durable sync API.
- `Nds.Desktop`: Windows WPF dashboard.
- `Nds.Tests`: deterministic cross-platform integration test harness; no real network is required for scenario tests.

The local data flow is probes -> immutable timestamped samples -> SQLite -> incident correlation -> UI/export. A remote agent commits samples and an outbox batch in one local transaction, then sends bounded batches over HTTPS with a client certificate. The controller requires a valid TLS client-certificate chain and matches the certificate thumbprint and agent ID against an explicitly trusted record. A unique batch ID makes replay idempotent. Received telemetry, clock-offset metadata, and an analysis-pending record are committed before incident correlation; startup and retries resume unfinished analysis. Agent sample timestamps retain the original reported time when the controller stores a skew-adjusted time. SQLite stores schema-versioned events, incidents, incident-to-sample phase links, devices, agents, diagnostics, configuration, outbound batches and received-batch deduplication/analysis state. Incident correlation merges repeated evidence, waits for stable recovery windows before resolving, and retains bounded samples before, during and after an incident. Device-specific claims are gated on observable support and user configuration; HT-EM4 checks do not authenticate, scrape, or infer link quality, while manual topology labels can contribute tentative MoCA/AP incident context.

## Runtime boundaries

The core libraries target `net10.0` and have no Windows UI dependency. Only WPF and Windows service hosting target Windows. Network I/O always has timeouts and caller cancellation. Any task with unbounded result size is rejected at configuration boundaries. Simulation is a development/test source and is visibly identified in output.

Subnet discovery is an operator-triggered service. It validates user authorization and requires the requested IPv4 CIDR to fit inside a prefix assigned to the selected local adapter, with a maximum of 256 addresses and concurrency of 32. Adapter inventory is broader than scanning: it can display IPv4/IPv6 addresses, but current discovery probes IPv4 ICMP only. The vendor database is empty unless the operator selects a local CSV.

