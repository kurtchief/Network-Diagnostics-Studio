# Hitron HT-EM4 integration

## Verified vendor documentation

Hitron's support guide documents the HT-EM4 browser GUI. It instructs the operator to identify the adapter's assigned IP in the network gateway's DHCP client list (the listed hostname is `REV_A1000000`), then enter the adapter IP in a browser. A browser authentication prompt appears. The guide describes a Status page with model, hardware/software/SoC versions, device and network MoCA versions, IP/MAC, link status, channel fields, and Ethernet TX/RX counters. It does not document an API, an HTML/DOM contract, a polling endpoint, or a credential-safe programmatic login flow. See [Hitron's HT-EM4 GUI guide](https://ussupport.hitrontech.com/portal/en/kb/articles/how-to-login-to-the-htem4-gui) and [HT-EM4 user manual](https://us.hitrontech.com/wp-content/uploads/2022/02/HTEM4_UM_001.pdf).

## What the app checks

Open **MoCA** and enter the management page's local root address. The check:

- sends an unauthenticated `GET` to that root only;
- accepts local/private addresses and local hostnames, disables redirects and system proxies, and keeps default TLS certificate validation enabled;
- uses a 3-second default timeout (configurable in the shared adapter client from 100 ms to 10 seconds) and caps a response body at 256 KiB;
- detects a browser authentication challenge or an HTML page containing `HT-EM4`, without retrying with credentials or storing the response body;
- can repeat the same check every five minutes while the dialog is open; the option is off by default and stops when the window closes.

This is an availability/capability result only. It does not measure the coax/MoCA link, parse status counters, or diagnose an outage. A management page response is not evidence that the adapter's MoCA link is healthy. When authentication is required, use the vendor's browser instructions manually; Studio does not automate the login prompt.

## Manual mode and topology

The general Network Diagnostics Studio probes remain useful when the adapter GUI cannot be reached. Add the adapter through **Devices**, enter a known local IP if available, and set its topology segment to `MoCA backhaul` when that association is accurate. For a remote AP monitor, set the agent connection type to Wi-Fi and its topology segment to `MoCA backhaul` in **Agents**. The incident engine uses the agent profile fields as operator-provided context and reports a tentative AP/MoCA segment hypothesis; device inventory labels are not automatically mapped to agent profiles, and the engine does not claim the HT-EM4 caused an outage.

The GUI includes configuration pages for IP mode, MoCA parameters, firmware, reboot, and reset. This integration never requests those pages or sends any configuration action.

## Validation boundary

Automated checks use synthetic HTTP responses and verify local-address validation, GET-only behavior, absence of authorization headers, Basic-auth challenge handling, redirect refusal, body-size limits, timeouts, and caller cancellation. They do not contact an HT-EM4. No real adapter firmware, HTML response, or accessible API schema has been validated. Consequently, automated telemetry parsing remains unsupported pending a vendor-published machine-readable contract or authorized, versioned real-device fixtures.

Run the fixture harness without connecting to a device:

```powershell
dotnet run --project tests/Nds.Tests/Nds.Tests.csproj --configuration Release
```

