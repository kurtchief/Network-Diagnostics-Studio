# Local discovery and topology

## What is collected

The Topology view reads the current Windows network adapter inventory through `NetworkInterface`, including adapter status, interface addresses and prefix lengths, gateways, DNS servers and MAC addresses. On Windows, it reads the IPv4 route table with `route.exe print -4` and the neighbor cache with `arp.exe -a`; on Linux builds, it uses `ip -4 route show` and `ip neigh show`. Commands use fixed executable names and argument lists without a shell, a three-second timeout, and a one-megabyte output cap. If a command is unavailable, denied, localized beyond the supported parser, or returns no parseable rows, the UI shows the available interface information and a warning.

IPv4 and IPv6 addresses are included in adapter inventory. Current subnet scanning is IPv4 only. It uses ICMP echo and best-effort reverse DNS; it does not scan ports or treat a missing reply as proof that a device is absent. Neighbor-cache MAC addresses and vendor names are shown only when the OS exposes them and the operator loads a local CSV dataset.

## Scan safety and limits

No subnet scan runs at startup or during ordinary monitoring. To start one, select a local adapter, keep the CIDR within an IPv4 prefix assigned to that adapter, check the authorization acknowledgement, and press **Discover devices**. The request is rejected unless all of those conditions hold. The scanner limits a pass to at most 256 usable hosts, concurrency to at most 32 probes (the UI uses 16), and each ICMP timeout to at most two seconds (the UI uses 800 ms). A `/23` or wider block is rejected by the default 256-host cap. Scans stay on the selected local adapter's assigned subnet; off-subnet/public ranges are rejected.

ICMP filtering, sleeping clients, VPN routes, host firewalls and stale ARP entries can produce incomplete results. A responsive IP is a discovery hint, not device identity proof. The app records the observation as locally discovered, separates it from a manual entry, and leaves topology parent links for an operator to edit. No vendor prefix is embedded in the product. Load an OUI CSV you trust, either with a six-hex-digit prefix in the first column or the IEEE `Registry,Assignment,Organization Name` shape. The dataset is limited to 10 MB and 100,000 rows, and entries are matched on the first 24 bits of a normalized MAC address.

## Topology records

The SQLite schema is now version 3. Its migrations add optional IP address, MAC address, manufacturer, connection type and source columns to the existing device table while preserving version 1 devices and parent/segment fields. Device IDs are stable local identifiers, MAC addresses are normalized before storage, and parent references must exist without a self-link or cycle. A parent cannot be removed while child devices still reference it. Manually entered, locally discovered and previously imported/unknown device sources are displayed separately.

## Verification

Fixtures cover Windows and Linux route/neighbor parsing, unavailable inventory warnings, subnet authorization and containment, host/concurrency caps, reverse-DNS and neighbor joins, vendor-dataset matching, parent cycles, and SQLite version-1 migration. Hardware/router discovery remains environment-specific; test on the operator's Windows network before relying on inventory coverage.
