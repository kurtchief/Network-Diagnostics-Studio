# Probe behavior and target setup

Monitoring targets are explicit, validated `MonitorTarget` records. Use a stable target ID and a role that reflects how a probe will be interpreted. A single failed target is evidence about that target only.

Supported probes:

- ICMP echo with IPv4/IPv6 support through the platform network stack.
- DNS address lookup using the configured system resolver.
- TCP connection checks with an explicit port.
- HTTP(S) response-header checks. TLS certificate validation remains enabled. HTTP status codes below 500 indicate reachability; server errors are recorded as failures.

The scheduler bounds active probes, reports per-target timestamps, isolates probe exceptions, and accepts cancellation. Intervals, timeouts, jitter and exponential failure backoff are validated and bounded. A DNS probe uses the system resolver; configuring a DNS server directly is not yet supported. ICMP can be filtered by hosts and networks, so use multiple independent targets and probe types when diagnosing loss.

Cross-platform checks use loopback services or deliberately invalid names and do not rely on public test hosts. Operating systems or restricted environments may block raw ICMP or loopback access; probe failures report the network error rather than treating this as a product success.
