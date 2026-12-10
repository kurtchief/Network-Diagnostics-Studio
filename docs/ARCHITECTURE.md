# Architecture

The solution separates platform-neutral monitoring and analysis from Windows UI and optional vendor adapters:

- `Nds.Core`: domain records, interfaces, validation, incident analysis, and configuration contracts.
- `Nds.Probes`: ICMP, DNS, TCP, and HTTPS implementations plus bounded scheduling.
- `Nds.Storage`: versioned SQLite schema (currently version 3), retention, and durable event/incident/device persistence.
- `Nds.Diagnostics`: local adapter/route/neighbor inventory, explicitly bounded subnet discovery, and report exporters.
- `Nds.Integrations`: opt-in UniFi and Hitron capability adapters.
- `Nds.Agent`: standalone controller/agent process and durable sync API.
- `Nds.Desktop`: Windows WPF dashboard.
- `Nds.Tests`: deterministic cross-platform integration test harness; no real network is required for scenario tests.

The data flow is probes -> immutable timestamped samples -> SQLite -> incident correlation -> UI/export. SQLite stores schema-versioned events, incidents, incident-to-sample phase links, devices, agents, diagnostics, configuration and an agent outbox. Incident correlation merges repeated evidence, waits for stable recovery windows before resolving, and retains bounded samples before, during and after an incident. A remote agent persists observations locally before sending them. Device-specific claims are gated on observable support and user configuration; the MoCA adapter starts in unsupported/manual mode until its actual interface is verified.

## Runtime boundaries

The core libraries target `net10.0` and have no Windows UI dependency. Only WPF and Windows service hosting target Windows. Network I/O always has timeouts and caller cancellation. Any task with unbounded result size is rejected at configuration boundaries. Simulation is a development/test source and is visibly identified in output.

Subnet discovery is an operator-triggered service. It validates user authorization and requires the requested IPv4 CIDR to fit inside a prefix assigned to the selected local adapter, with a maximum of 256 addresses and concurrency of 32. Adapter inventory is broader than scanning: it can display IPv4/IPv6 addresses, but current discovery probes IPv4 ICMP only. The vendor database is empty unless the operator selects a local CSV.
