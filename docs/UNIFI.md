# UniFi Network integration

## Supported connection

The optional connector calls the local, documented UniFi Network Integration API over HTTPS. Configure the console origin (for example, `https://192.168.1.1`) and create an API key in **UniFi Network → Integrations**. The connector sends that key in the documented `X-API-KEY` header and uses the local base path `/proxy/network/integration`.

The connector issues `GET` requests only:

| Request | Use |
|---|---|
| `/v1/info` | Read Network application information and its version when returned |
| `/v1/sites` | Discover local sites and select a site ID |
| `/v1/sites/{siteId}/devices` | Read adopted device names, models, firmware and reported state |
| `/v1/sites/{siteId}/clients` | Read connected-client names, addresses, type and connection time |
| `/v1/sites/{siteId}/wans` | Read WAN interface definitions |

Requests are serialized and spaced by at least 250 ms by default. Pagination is capped at 1,000 entries by default and at 2,000 maximum. Each response is limited to 2 MiB. HTTP 401, 403, 404, 429, redirects, timeouts, TLS errors, and invalid responses are reported as distinct safe errors. Credentials are not included in errors or logs.

TLS certificate validation remains enabled. The connector does not accept a certificate-warning bypass. Use a console certificate trusted by Windows, or install the correct certificate authority through the normal administrator-managed process before connecting.

The API key is stored in the current Windows user's Credential Manager. The console address and chosen site ID are stored in the local application database. Inventory refresh is manual. Saving a snapshot is optional and unchecked by default because it includes client names, IP addresses, and MAC addresses.

## Capability boundaries

- Device `state` is reported by the console; it is not an independent probe and does not prove cause.
- WAN results are interface definitions. The connector does not infer WAN health from that list.
- Connected-client records do not promise BSSID, RSSI, roaming, or MoCA-backhaul telemetry.
- A general read-only event feed is not defined in the public Network API documentation reviewed for this connector. No private route is guessed. General event collection remains unsupported until Ubiquiti documents a suitable endpoint. Ubiquiti documents guest-specific webhooks separately; this application does not configure webhook receivers.
- Local Network API fields and availability vary by installed Network version. The console's **Integrations → Documentation** is authoritative for that installation. A 404 or an unknown version is shown as unsupported/unknown rather than treated as proof of device failure.
- No real UDR7 or HT-EM4 hardware validation has been performed. All automated connector checks use synthetic HTTP fixtures.

## Validation

Run the cross-platform fixture harness without connecting to a console:

```powershell
dotnet run --project tests/Nds.Tests/Nds.Tests.csproj --configuration Release
```

For manual validation on a console you administer:

1. In UniFi Network, open **Integrations** and review the version-specific API documentation.
2. Create a key with the smallest available read permission. Keep it out of source control and shell history.
3. In Network Diagnostics Studio, open **UniFi**, enter the local HTTPS console origin and key, and use **Test & load sites**.
4. Select the returned site and use **Refresh inventory**. Compare reported device state and client data with the console UI.
5. Leave snapshot saving off unless you explicitly want client identifiers stored in the local diagnostics database.
6. Verify a bad key gives an authentication error, a read-restricted key gives a permission error, and a certificate that Windows does not trust is rejected.

Official references:

- [Getting Started with the Official UniFi API](https://help.ui.com/hc/en-us/articles/30076656117655-Getting-Started-with-the-Official-UniFi-API)
- [Connect to the Network API and local base URL](https://help.ui.com/hc/en-us/articles/45659771676695-Automate-Hotspot-Guest-Management)
- [UniFi Network API: List Connected Clients](https://developer.ui.com/network/v11.0.97/getconnectedclientoverviewpage)
- [UniFi Network API: List Adopted Devices](https://developer.ui.com/network/v10.6.102/getadopteddeviceoverviewpage)
- [UniFi Network API v11.0.97](https://developer.ui.com/network/v11.0.97)

