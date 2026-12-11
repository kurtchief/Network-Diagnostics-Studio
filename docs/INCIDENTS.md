# Incident correlation and storage

The incident engine operates on synchronized, timestamped probe windows. It uses target roles and agent connection/topology metadata; it does not infer a physical fault from one lost ping. Current hypotheses are heuristic confidence scores, not calibrated probabilities.

The rules are intentionally conservative:

- Two or more public IP targets failing while the configured gateway succeeds suggests WAN, gateway forwarding, or upstream reachability. The evidence cannot choose among those causes.
- Public IP success with DNS resolver failure suggests the DNS path.
- Gateway probe failures from multiple agents suggest gateway/LAN reachability, with hardware cause unresolved.
- One wireless agent failing while another remains healthy suggests a client/AP path. A configured `MoCA` or `backhaul` topology association adds a tentative MoCA/AP segment hypothesis.
- One external endpoint failing while another works is classified as endpoint-specific. A lone failed endpoint does not become a network-wide incident.

Repeated windows for the same segment update a single open incident. Two all-success windows are required to resolve it. A short recurrence inside the deduplication interval reuses the incident. Each record retains start, end, duration, affected agents and targets, support and contrary evidence, confidence, simulation state, resolution time, and bounded before/during/after probe snapshots.

## Simulated acceptance scenarios

The cross-platform `Nds.Tests` harness uses deterministic samples for the user-visible classifications. These cases are simulation evidence, not claims about a live network:

| Scenario | Fixture and expected result |
|---|---|
| Wired monitor stays healthy while a remote Wi-Fi agent on a configured MoCA backhaul fails | `incident scenarios, dedupe, recovery, and context` expects a tentative MoCA/AP hypothesis and confidence below 0.7; the evidence cannot identify the physical cause. |
| Gateway succeeds while two public IPs and HTTPS fail | The same scenario expects WAN/upstream and preserves contrary evidence that ICMP filtering or a shared probe limitation can resemble reachability loss. |
| Public IP succeeds while DNS fails | The scenario expects the DNS path. |
| Two wired agents lose gateway and public-IP targets | The scenario expects gateway/LAN, lists all failed targets and agents, and retains contrary evidence that probe loss does not prove hardware failure. |
| One external endpoint fails while another works | The scenario expects an endpoint-specific result; one failed endpoint alone creates no network-wide incident. |
| HT-EM4 management response is unsupported or requires authentication | `Hitron capability checks are local, read-only, and authentication-free` reports unsupported/auth-required without credentials, then verifies a generic `localhost` DNS probe still succeeds. This does not validate HT-EM4 telemetry or hardware. |
| An agent loses controller access and later reconnects | `agent outbox survives controller downtime and replays over mutually authenticated TLS` verifies local queuing and replay deduplication against a loopback test controller. |
| An incident is exported with complete context | Incident scenario, SQLite round-trip, and CSV/JSON/HTML/PDF fixture checks cover the hypothesis fields, duration/end, impacted agents/targets, evidence, contrary evidence, simulation label, and before/during/after samples. |

All fixture groups run in both GitHub Actions jobs where supported. The loopback controller and resolver are test endpoints; no external device, endpoint, or network is used.

SQLite uses `PRAGMA user_version` migrations, WAL, parameterized commands, idempotent telemetry inserts, and a bounded busy timeout. The default retention policy keeps telemetry for 30 days (up to two million samples), resolved incidents for 365 days (up to 20,000), and diagnostic rows for 90 days (up to 100,000). Open incidents are not deleted by retention. Retention runs when the incident coordinator initializes. Backups use SQLite's online backup API.

If a write lock remains held beyond its configured busy timeout, SQLite reports an error to the caller. The caller should surface the failure and retry at a higher layer; monitoring must not silently discard the event. Telemetry and outbox writes use stable IDs so a retry is safe.
