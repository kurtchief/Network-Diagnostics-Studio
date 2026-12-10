# Architecture

The solution separates platform-neutral monitoring and analysis from Windows UI and optional vendor adapters:

- `Nds.Core`: domain records, interfaces, validation, incident analysis, and configuration contracts.
- `Nds.Probes`: ICMP, DNS, TCP, and HTTPS implementations plus bounded scheduling.
- `Nds.Storage`: versioned SQLite schema, retention, and durable event/incident persistence.
- `Nds.Diagnostics`: local interface inventory, bounded diagnostics, and report exporters.
- `Nds.Integrations`: opt-in UniFi and Hitron capability adapters.
- `Nds.Agent`: standalone controller/agent process and durable sync API.
- `Nds.Desktop`: Windows WPF dashboard.
- `Nds.Tests`: deterministic cross-platform integration test harness; no real network is required for scenario tests.

The data flow is probes -> immutable timestamped samples -> SQLite -> incident correlation -> UI/export. SQLite stores schema-versioned events, incidents, incident-to-sample phase links, devices, agents, diagnostics, configuration and an agent outbox. Incident correlation merges repeated evidence, waits for stable recovery windows before resolving, and retains bounded samples before, during and after an incident. A remote agent persists observations locally before sending them. Device-specific claims are gated on observable support and user configuration; the MoCA adapter starts in unsupported/manual mode until its actual interface is verified.

## Runtime boundaries

The core libraries target `net10.0` and have no Windows UI dependency. Only WPF and Windows service hosting target Windows. Network I/O always has timeouts and caller cancellation. Any task with unbounded result size is rejected at configuration boundaries. Simulation is a development/test source and is visibly identified in output.
