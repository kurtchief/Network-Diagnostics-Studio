using System.Net;
using System.Text;
using System.Text.Json;
using Nds.Core;
using Nds.Storage;

namespace Nds.Diagnostics;

public sealed record IncidentReportDocument(DateTimeOffset GeneratedUtc, IncidentRecord Incident,
    IReadOnlyList<DiagnosticRecord> Diagnostics, IReadOnlyList<DeviceProfile> Devices,
    IReadOnlyList<string> SuggestedActions);

public sealed class IncidentReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<IncidentReportDocument> CreateAsync(IncidentRecord incident, SqliteEventStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        ArgumentNullException.ThrowIfNull(store);
        var diagnostics = await store.GetDiagnosticsForIncidentAsync(incident.Id, cancellationToken).ConfigureAwait(false);
        var devices = await store.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
        return new IncidentReportDocument(DateTimeOffset.UtcNow, incident, diagnostics, devices,
            GetSuggestedActions(incident.Analysis));
    }

    public static Task ExportJsonAsync(IncidentReportDocument report, string path, CancellationToken cancellationToken = default) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, JsonOptions), Encoding.UTF8, cancellationToken);

    public static Task ExportCsvAsync(IncidentReportDocument report, string path, CancellationToken cancellationToken = default) =>
        File.WriteAllTextAsync(path, RenderCsv(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);

    public static Task ExportHtmlAsync(IncidentReportDocument report, string path, CancellationToken cancellationToken = default) =>
        File.WriteAllTextAsync(path, RenderHtml(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);

    public static Task ExportPdfAsync(IncidentReportDocument report, string path, CancellationToken cancellationToken = default) =>
        File.WriteAllBytesAsync(path, RenderPdf(report), cancellationToken);

    public static string RenderCsv(IncidentReportDocument report)
    {
        var builder = new StringBuilder();
        builder.AppendLine("record_type,timestamp_utc,incident_id,segment,confidence,source,description,target,result,latency_ms,simulated,payload");
        Row("incident", report.Incident.Analysis.StartedUtc, report.Incident.Id.ToString("D"),
            report.Incident.Analysis.Segment.ToString(), report.Incident.Analysis.Confidence.ToString("P0"),
            "incident analyzer", $"{report.Incident.State}; duration {report.Incident.Analysis.Duration.TotalSeconds:0.0}s",
            string.Join("; ", report.Incident.Analysis.ImpactedTargets), report.Incident.State.ToString(), null,
            report.Incident.Analysis.IsSimulated, string.Empty);
        foreach (var evidence in report.Incident.Analysis.Evidence)
            Row("evidence", evidence.TimestampUtc, report.Incident.Id.ToString("D"), report.Incident.Analysis.Segment.ToString(),
                report.Incident.Analysis.Confidence.ToString("P0"), evidence.Source, evidence.Description, string.Empty,
                evidence.SupportsHypothesis ? "supports" : "contrary", null, report.Incident.Analysis.IsSimulated, string.Empty);
        foreach (var contrary in report.Incident.Analysis.ContraryEvidence)
            Row("contrary_evidence", report.Incident.Analysis.EndedUtc, report.Incident.Id.ToString("D"), report.Incident.Analysis.Segment.ToString(),
                report.Incident.Analysis.Confidence.ToString("P0"), "incident analyzer", contrary, string.Empty, "contrary", null,
                report.Incident.Analysis.IsSimulated, string.Empty);
        foreach (var snapshot in report.Incident.ContextSnapshots ?? [])
        {
            var sample = snapshot.Sample;
            Row(snapshot.Phase.ToString().ToLowerInvariant(), sample.TimestampUtc, report.Incident.Id.ToString("D"),
                sample.TopologySegment ?? report.Incident.Analysis.Segment.ToString(), report.Incident.Analysis.Confidence.ToString("P0"),
                sample.AgentId, sample.ErrorMessage ?? sample.ErrorCode ?? (sample.Succeeded ? "probe succeeded" : "probe failed"),
                sample.TargetName, sample.Succeeded ? "success" : "failure", sample.LatencyMs,
                sample.IsSimulated, sample.Kind.ToString());
        }
        foreach (var diagnostic in report.Diagnostics)
            Row("diagnostic", diagnostic.TimestampUtc, report.Incident.Id.ToString("D"), report.Incident.Analysis.Segment.ToString(),
                report.Incident.Analysis.Confidence.ToString("P0"), diagnostic.Source, diagnostic.Kind, string.Empty,
                "captured", null, report.Incident.Analysis.IsSimulated, diagnostic.PayloadJson);
        foreach (var device in report.Devices)
            Row("device", report.GeneratedUtc, report.Incident.Id.ToString("D"), device.TopologySegment ?? string.Empty,
                report.Incident.Analysis.Confidence.ToString("P0"), device.SourceLabel, device.Name, device.IpAddress ?? string.Empty,
                device.Kind, null, false, string.Join("; ", new[] { device.MacAddress, device.Manufacturer, device.ParentId }.Where(value => !string.IsNullOrWhiteSpace(value))));
        foreach (var suggestion in report.SuggestedActions)
            Row("suggestion", report.GeneratedUtc, report.Incident.Id.ToString("D"), report.Incident.Analysis.Segment.ToString(),
                report.Incident.Analysis.Confidence.ToString("P0"), "investigation guidance", suggestion, string.Empty,
                "suggested", null, report.Incident.Analysis.IsSimulated, string.Empty);
        return builder.ToString();

        void Row(string type, DateTimeOffset timestamp, string incidentId, string segment, string confidence,
            string source, string description, string target, string result, double? latency, bool simulated, string payload) =>
            builder.AppendLine(string.Join(',', new[] { type, timestamp.ToUniversalTime().ToString("O"), incidentId, segment,
                confidence, source, description, target, result, latency?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                simulated ? "true" : "false", payload }.Select(EscapeCsv)));
    }

    public static string RenderHtml(IncidentReportDocument report)
    {
        var analysis = report.Incident.Analysis;
        var evidence = string.Join("", analysis.Evidence.Select(item => $"<li><time>{Encode(item.TimestampUtc.ToUniversalTime().ToString("O"))}</time> <strong>{(item.SupportsHypothesis ? "Supports" : "Contrary evidence")}</strong> — {Encode(item.Description)} <span>Source: {Encode(item.Source)}</span></li>"));
        var contrary = string.Join("", analysis.ContraryEvidence.Select(item => $"<li>{Encode(item)}</li>"));
        var samples = string.Join("", (report.Incident.ContextSnapshots ?? []).Select(snapshot =>
        {
            var sample = snapshot.Sample;
            return $"<tr><td>{Encode(snapshot.Phase.ToString())}</td><td>{Encode(sample.TimestampUtc.ToUniversalTime().ToString("O"))}</td><td>{Encode(sample.AgentId)}</td><td>{Encode(sample.TargetName)}</td><td>{(sample.Succeeded ? "Reachable" : "Failed")}</td><td>{(sample.LatencyMs is { } ms ? Encode($"{ms:0.0} ms") : "—")}</td><td>{(sample.IsSimulated ? "SIMULATED" : "LIVE")}</td></tr>";
        }));
        var diagnostics = string.Join("", report.Diagnostics.Select(diagnostic =>
            $"<details><summary>{Encode(diagnostic.Kind)} · {Encode(diagnostic.TimestampUtc.ToUniversalTime().ToString("O"))} · {Encode(diagnostic.Source)}</summary><pre>{Encode(FormatPayload(diagnostic.PayloadJson))}</pre></details>"));
        var devices = string.Join("", report.Devices.Select(device =>
            $"<tr><td>{Encode(device.Name)}</td><td>{Encode(device.Kind)}</td><td>{Encode(device.IpAddress ?? "—")}</td><td>{Encode(device.MacAddress ?? "—")}</td><td>{Encode(device.Manufacturer ?? "Unknown")}</td><td>{Encode(device.SourceLabel)}</td></tr>"));
        var suggestions = string.Join("", report.SuggestedActions.Select(item => $"<li>{Encode(item)}</li>"));
        var simulationLabel = analysis.IsSimulated ? "SIMULATED SCENARIO" : "LIVE OBSERVATIONS";
        return $$$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Incident {{{Encode(analysis.Segment.ToString())}}} · Network Diagnostics Studio</title>
            <style>
            :root{color-scheme:light;--ink:#15263d;--muted:#5d6e82;--line:#d8e2ec;--surface:#fff;--page:#f2f6fa;--accent:#087daF;--warn:#b4233f}
            *{box-sizing:border-box}body{margin:0;background:var(--page);color:var(--ink);font:15px/1.5 Segoe UI,Arial,sans-serif}
            main{max-width:1040px;margin:32px auto;padding:0 20px}header,.card{background:var(--surface);border:1px solid var(--line);border-radius:14px;padding:24px;margin-bottom:16px}
            h1{margin:.2em 0;font-size:30px}h2{font-size:18px;margin:0 0 12px}p,.muted{color:var(--muted)}.badge{font-size:11px;font-weight:700;letter-spacing:.08em;color:var(--accent)}
            table{width:100%;border-collapse:collapse;font-size:13px}th,td{text-align:left;padding:9px;border-bottom:1px solid var(--line);vertical-align:top}th{font-size:10px;letter-spacing:.08em;color:var(--muted)}
            li{margin:8px 0}time,pre{font-family:Consolas,monospace;font-size:12px}details{border:1px solid var(--line);border-radius:8px;padding:12px;margin:8px 0}pre{white-space:pre-wrap;overflow-wrap:anywhere;background:var(--page);padding:12px;border-radius:6px}
            svg{display:block;width:100%;height:auto;max-height:480px}.confidence{font-size:24px;color:var(--accent);font-weight:650}.warning{color:var(--warn)}
            @media print{body{background:#fff}main{margin:0 auto}.card,header{break-inside:avoid;box-shadow:none}}
            </style></head><body><main>
            <header><div class="badge">NETWORK DIAGNOSTICS STUDIO · {{{simulationLabel}}}</div><h1>{{{Encode(analysis.Segment.ToString())}}}</h1>
            <p>{{{Encode(report.Incident.State.ToString())}}} · Started {{{Encode(analysis.StartedUtc.ToUniversalTime().ToString("O"))}}} · Ended {{{Encode(analysis.EndedUtc.ToUniversalTime().ToString("O"))}}} · Duration {{{analysis.Duration.TotalSeconds:0.0}}} s</p>
            <p class="confidence">{{{analysis.Confidence:P0}}} heuristic confidence</p><p>Generated {{{Encode(report.GeneratedUtc.ToUniversalTime().ToString("O"))}}}. This is a probable-segment assessment based on the evidence below; it does not prove root cause.</p></header>
            <section class="card"><h2>Impacted agents and targets</h2><p>Agents: {{{Encode(string.Join(", ", analysis.ImpactedAgents))}}}</p><p>Targets: {{{Encode(string.Join(", ", analysis.ImpactedTargets))}}}</p>{{{BuildTopologySvg(report.Devices)}}}</section>
            <section class="card"><h2>Evidence</h2><ul>{{{evidence}}}</ul><h2>Contrary evidence and uncertainty</h2><ul>{{{contrary}}}</ul></section>
            <section class="card"><h2>Before, during and after samples</h2><table><thead><tr><th>PHASE</th><th>UTC TIME</th><th>AGENT</th><th>TARGET</th><th>RESULT</th><th>LATENCY</th><th>SOURCE</th></tr></thead><tbody>{{{samples}}}</tbody></table></section>
            <section class="card"><h2>Local devices</h2><table><thead><tr><th>NAME</th><th>TYPE</th><th>IP</th><th>MAC</th><th>MANUFACTURER</th><th>SOURCE</th></tr></thead><tbody>{{{devices}}}</tbody></table></section>
            <section class="card"><h2>Captured diagnostics</h2>{{{(diagnostics.Length == 0 ? "<p class=\"muted\">No diagnostics have been captured for this incident.</p>" : diagnostics)}}}</section>
            <section class="card"><h2>Suggested investigation steps</h2><ul>{{{suggestions}}}</ul></section>
            </main></body></html>
            """;
    }

    public static byte[] RenderPdf(IncidentReportDocument report) => MinimalPdfWriter.Write(BuildTextLines(report));

    public static IReadOnlyList<string> GetSuggestedActions(IncidentCandidate analysis)
    {
        var suggestions = new List<string>
        {
            "Compare timestamps and outcomes from independent wired and wireless agents before attributing cause.",
            "Treat missing ICMP replies as uncertain evidence; repeat with TCP or HTTPS checks where appropriate."
        };
        suggestions.Add(analysis.Segment switch
        {
            IncidentSegment.WanOrUpstream => "Compare gateway reachability with at least two independent public IP and HTTPS targets; inspect the gateway WAN state and upstream modem logs.",
            IncidentSegment.DnsPath => "Resolve the same host through the system resolver and each configured DNS server; compare returned addresses and timeout behavior.",
            IncidentSegment.GatewayOrLan => "Check gateway uptime, LAN interface state, switch/AP power and local route changes; current probes cannot identify a specific hardware fault.",
            IncidentSegment.ClientWifi => "Compare wired and wireless agents, BSSID, signal and roaming timestamps; inspect the client-to-AP radio path.",
            IncidentSegment.MocaBackhaulOrAccessPoint => "Compare the affected AP with a wired agent and inspect the AP uplink/MoCA adapter telemetry if available.",
            IncidentSegment.ExternalEndpoint => "Repeat the affected endpoint check from another network and compare unrelated public destinations before declaring a local outage.",
            _ => "Collect additional gateway, DNS, route and endpoint observations to narrow the affected network segment."
        });
        if (analysis.ContraryEvidence.Count > 0) suggestions.Add("Review contrary evidence in this report; it lowers certainty in the probable segment.");
        return suggestions;
    }

    private static IReadOnlyList<string> BuildTextLines(IncidentReportDocument report)
    {
        var analysis = report.Incident.Analysis;
        var lines = new List<string>
        {
            "NETWORK DIAGNOSTICS STUDIO - INCIDENT REPORT",
            analysis.IsSimulated ? "SIMULATED SCENARIO - NOT LIVE NETWORK DATA" : "LIVE OBSERVATIONS",
            $"Incident ID: {report.Incident.Id:D}", $"State: {report.Incident.State}", $"Probable segment: {analysis.Segment}",
            $"Confidence: {analysis.Confidence:P0} (heuristic)", $"Started UTC: {analysis.StartedUtc:O}", $"Ended UTC: {analysis.EndedUtc:O}",
            $"Duration: {analysis.Duration.TotalSeconds:0.0} seconds", $"Generated UTC: {report.GeneratedUtc:O}",
            "This segment assessment is uncertain and does not prove root cause.", string.Empty,
            "IMPACTED AGENTS", string.Join(", ", analysis.ImpactedAgents), "IMPACTED TARGETS", string.Join(", ", analysis.ImpactedTargets), string.Empty,
            "EVIDENCE"
        };
        lines.AddRange(analysis.Evidence.Select(item => $"[{item.TimestampUtc:O}] {(item.SupportsHypothesis ? "Supports" : "Contrary")}: {item.Description} (Source: {item.Source})"));
        lines.Add("CONTRARY EVIDENCE AND UNCERTAINTY");
        lines.AddRange(analysis.ContraryEvidence.Select(item => $"- {item}"));
        lines.Add("SAMPLES (BEFORE / DURING / AFTER)");
        lines.AddRange((report.Incident.ContextSnapshots ?? []).Select(snapshot =>
        {
            var sample = snapshot.Sample;
            return $"{snapshot.Phase} {sample.TimestampUtc:O} | {sample.AgentId} | {sample.TargetName} | {(sample.Succeeded ? "reachable" : "failed")} | {(sample.LatencyMs is { } latency ? $"{latency:0.0} ms" : "no latency")} | {(sample.IsSimulated ? "SIMULATED" : "LIVE")}";
        }));
        lines.Add("LOCAL DEVICES");
        lines.AddRange(report.Devices.Select(device => $"{device.Name} | {device.Kind} | {device.IpAddress ?? "no IP"} | {device.MacAddress ?? "no MAC"} | {device.SourceLabel}"));
        lines.Add("CAPTURED DIAGNOSTICS");
        lines.AddRange(report.Diagnostics.Select(diagnostic => $"{diagnostic.TimestampUtc:O} | {diagnostic.Kind} | {diagnostic.Source}: {FormatPayload(diagnostic.PayloadJson)}"));
        lines.Add("SUGGESTED INVESTIGATION STEPS");
        lines.AddRange(report.SuggestedActions.Select((item, index) => $"{index + 1}. {item}"));
        return lines.SelectMany(Wrap).ToArray();

        static IEnumerable<string> Wrap(string value)
        {
            if (value.Length == 0) { yield return string.Empty; yield break; }
            while (value.Length > 100)
            {
                var cut = value.LastIndexOf(' ', 100);
                if (cut < 20) cut = 100;
                yield return value[..cut];
                value = "  " + value[(cut + 1)..];
            }
            yield return value;
        }
    }

    private static string BuildTopologySvg(IReadOnlyList<DeviceProfile> devices)
    {
        if (devices.Count == 0) return "<p class=\"muted\">No local topology devices were recorded.</p>";
        try { TopologyValidator.Validate(devices); }
        catch (ArgumentException) { return "<p class=\"warning\">Topology links were not included because stored relationships failed validation.</p>"; }
        var byId = devices.ToDictionary(device => device.Id, StringComparer.OrdinalIgnoreCase);
        var depth = devices.ToDictionary(device => device.Id, device => GetDepth(device), StringComparer.OrdinalIgnoreCase);
        var rows = devices.GroupBy(device => depth[device.Id]).OrderBy(group => group.Key).ToArray();
        var maxNodes = rows.Max(row => row.Count());
        var width = Math.Clamp(maxNodes * 220 + 40, 640, 1400);
        var height = Math.Max(120, (rows.Length * 120) + 30);
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var items = row.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            for (var index = 0; index < items.Length; index++) positions[items[index].Id] = (width * (index + 1d) / (items.Length + 1), 45 + row.Key * 120);
        }
        var svg = new StringBuilder($"<svg role=\"img\" aria-label=\"Local device topology\" viewBox=\"0 0 {width} {height}\" xmlns=\"http://www.w3.org/2000/svg\"><g fill=\"none\" stroke=\"#9aabba\" stroke-width=\"2\">");
        foreach (var device in devices.Where(device => device.ParentId is not null))
        {
            var parent = byId[device.ParentId!];
            var from = positions[parent.Id]; var to = positions[device.Id];
            svg.Append($"<path d=\"M{from.X:0.0},{from.Y + 28:0.0} L{from.X:0.0},{(from.Y + to.Y) / 2:0.0} L{to.X:0.0},{(from.Y + to.Y) / 2:0.0} L{to.X:0.0},{to.Y - 28:0.0}\"/>");
        }
        svg.Append("</g>");
        foreach (var device in devices)
        {
            var position = positions[device.Id];
            var color = device.IsManuallyAdded ? "#15966d" : device.IsDiscovered ? "#168bb5" : "#65758b";
            svg.Append($"<g><rect x=\"{position.X - 100:0.0}\" y=\"{position.Y - 28:0.0}\" width=\"200\" height=\"56\" rx=\"10\" fill=\"#fff\" stroke=\"{color}\"/><text x=\"{position.X:0.0}\" y=\"{position.Y - 3:0.0}\" text-anchor=\"middle\" font-family=\"Arial\" font-size=\"12\" fill=\"#15263d\">{Encode(device.Name)}</text><text x=\"{position.X:0.0}\" y=\"{position.Y + 15:0.0}\" text-anchor=\"middle\" font-family=\"Arial\" font-size=\"10\" fill=\"#5d6e82\">{Encode(device.IpAddress ?? device.Kind)}</text></g>");
        }
        return svg.Append("</svg>").ToString();

        int GetDepth(DeviceProfile device)
        {
            var current = device;
            var value = 0;
            while (current.ParentId is { } parent && byId.TryGetValue(parent, out var ancestor)) { value++; current = ancestor; }
            return value;
        }
    }

    private static string FormatPayload(string json)
    {
        try { return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions { WriteIndented = true }); }
        catch (JsonException) { return json; }
    }

    private static string EscapeCsv(string value)
    {
        // Spreadsheet applications may evaluate imported cells beginning with formula markers,
        // even when the value is correctly CSV-quoted. Prefix an apostrophe in those cases.
        var first = value.AsSpan().TrimStart();
        if (!first.IsEmpty && first[0] is '=' or '+' or '-' or '@') value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}

internal static class MinimalPdfWriter
{
    public static byte[] Write(IReadOnlyList<string> lines)
    {
        const int linesPerPage = 48;
        var pages = lines.Chunk(linesPerPage).ToArray();
        if (pages.Length == 0) pages = [[]];
        var fontId = 3 + pages.Length * 2;
        var objectCount = fontId;
        using var stream = new MemoryStream();
        var offsets = new long[objectCount + 1];
        WriteText("%PDF-1.4\n%Network Diagnostics Studio\n");
        WriteObject(1, "<< /Type /Catalog /Pages 2 0 R >>");
        var kids = string.Join(' ', Enumerable.Range(0, pages.Length).Select(index => $"{3 + index * 2} 0 R"));
        WriteObject(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages.Length} >>");
        for (var index = 0; index < pages.Length; index++)
        {
            var pageId = 3 + index * 2;
            var contentId = pageId + 1;
            WriteObject(pageId, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {contentId} 0 R >>");
            var content = BuildContent(pages[index]);
            var contentBytes = Encoding.ASCII.GetBytes(content);
            WriteRawObject(contentId, $"<< /Length {contentBytes.Length} >>\nstream\n", contentBytes, "\nendstream");
        }
        WriteObject(fontId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var xrefOffset = stream.Length;
        WriteText($"xref\n0 {objectCount + 1}\n0000000000 65535 f \n");
        for (var objectId = 1; objectId <= objectCount; objectId++)
            WriteText($"{offsets[objectId]:D10} 00000 n \n");
        WriteText($"trailer\n<< /Size {objectCount + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return stream.ToArray();

        void WriteObject(int id, string contents) => WriteRawObject(id, contents, [], string.Empty);

        void WriteRawObject(int id, string prefix, byte[] body, string suffix)
        {
            offsets[id] = stream.Length;
            WriteText($"{id} 0 obj\n{prefix}");
            stream.Write(body);
            WriteText($"{suffix}\nendobj\n");
        }

        void WriteText(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes);
        }
    }

    private static string BuildContent(IReadOnlyList<string> lines)
    {
        var builder = new StringBuilder("BT\n/F1 10 Tf\n50 790 Td\n14 TL\n");
        foreach (var line in lines)
        {
            builder.Append('(').Append(EscapePdf(line)).Append(") Tj\nT*\n");
        }
        builder.Append("ET\n");
        return builder.ToString();
    }

    private static string EscapePdf(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character is '\\' or '(' or ')') builder.Append('\\').Append(character);
            else if (character < 0x20 || character > 0x7e) builder.Append('?');
            else builder.Append(character);
        }
        return builder.ToString();
    }
}
