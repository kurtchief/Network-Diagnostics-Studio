# Incident diagnostics and reports

Incident diagnostics run only while the desktop controller is monitoring. When the incident coordinator opens an incident, the desktop queues one request per incident and invokes the local providers. The in-memory channel has a default capacity of 16 (configurable from 1 through 128). A full queue is reported in the dashboard status; samples and incident evidence remain stored. Queued work is not durable across process exit. Completed results, including provider errors and unsupported capability messages, are stored in the local SQLite database.

## Diagnostic providers

- **Network snapshot:** captures the local adapter, route, gateway, DNS-server and neighbor inventory. On Windows it also reads `netsh wlan show interfaces` when the WLAN command returns recognizable fields. The Wi-Fi parser currently recognizes English field labels; localized output may be reported as unsupported. Other platforms return an explicit unsupported result for Wi-Fi details. No packet contents are captured.
- **Traceroute:** uses ICMP TTL probes directly, without a shell command. It traces at most two impacted, literal-IP ICMP targets, with a 20-hop limit and 700 ms per-hop timeout. Destination name lookup is bounded to three seconds. Routers may suppress or rate-limit TTL-expired responses, so missing hops do not prove a path failure. No elevated privileges are requested.
- **DNS comparison:** compares the system resolver with up to two DNS server addresses from local adapter configuration, for at most two impacted DNS hostnames. It requests A and AAAA records over UDP with a two-second timeout. It does not fall back to TCP for truncated replies, follow CNAME records itself, or claim that differing answers prove a fault; resolver policy, caching, and split-horizon DNS can explain differences.
- **Unsupported or failed commands:** providers save a timestamped result with source and an explanatory warning/error. They do not block monitoring.

## Reports

The incident detail view can export CSV, JSON, HTML, or PDF through a user-selected save path. Reports include incident state and duration, probable segment and heuristic confidence, impacted agents and targets, evidence and contrary evidence, before/during/after samples, source and timestamps, available diagnostics, local device inventory, and investigation suggestions. Simulated observations retain an explicit simulated label. HTML includes an escaped SVG topology snapshot and is safe to open as a local file; CSV cells beginning with spreadsheet formula markers are prefixed to prevent formula execution in spreadsheet software.

PDF is an in-process, text-based PDF 1.4 writer with no third-party runtime dependency. It includes the report evidence and a textual device inventory, while the HTML report provides the graphical topology snapshot. The automated test checks the PDF signature, cross-reference marker and EOF marker; PDF rendering in a desktop viewer has not yet been manually verified. Non-ASCII glyphs are replaced with `?` in this compact PDF implementation. PDFsharp 6.5 and later require choosing AGPL or a commercial license, so the project does not include it without an established compatible licensing decision ([official PDFsharp license](https://docs.pdfsharp.net/LICENSE.html), [license loading requirements](https://docs.pdfsharp.net/General/License/License-loading.html)).

Reports are generated from the local incident and stored diagnostic snapshot at export time. They do not claim root cause, and later-arriving evidence appears only in a newly exported report. Review sensitive local device names, addresses, and diagnostic payloads before sharing an export.

## Verification

Automated coverage uses deterministic fixtures and loopback-only DNS/TCP endpoints. It verifies queue bounds, traceroute and Wi-Fi parsing, explicit resolver comparison, storage/worker persistence, CSV formula neutralization, JSON round-trip, HTML escaping/topology output, and PDF structure. No live external traceroute, DNS server, Wi-Fi adapter, or router was used for the fixture tests. Operator validation on the intended Windows network remains necessary for router behavior and localized WLAN output.
