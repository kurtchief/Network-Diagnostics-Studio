namespace Nds.Core;

/// <summary>Produces evidence-based segment hypotheses from one synchronized observation window.</summary>
public sealed class IncidentAnalyzer
{
    private static readonly TimeSpan MaxSkew = TimeSpan.FromSeconds(15);

    public IncidentCandidate? Analyze(IEnumerable<ProbeSample> input, IReadOnlyCollection<AgentProfile>? agents = null)
    {
        var samples = input.OrderBy(s => s.TimestampUtc).ToArray();
        if (samples.Length == 0) return null;
        var latest = samples[^1].TimestampUtc;
        samples = samples.Where(s => latest - s.TimestampUtc <= MaxSkew).ToArray();
        var current = samples.GroupBy(s => (s.AgentId, s.TargetId)).Select(g => g.Last()).ToArray();
        var profiles = (agents ?? []).ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var failedPublic = current.Where(s => !s.Succeeded && s.Role == TargetRole.PublicIp).ToArray();
        var publicOk = current.Where(s => s.Succeeded && s.Role == TargetRole.PublicIp).ToArray();
        var gatewayFailed = current.Where(s => !s.Succeeded && s.Role == TargetRole.Gateway).ToArray();
        var gatewayOk = current.Where(s => s.Succeeded && s.Role == TargetRole.Gateway).ToArray();
        var dnsFailed = current.Where(s => !s.Succeeded && s.Role == TargetRole.DnsResolver).ToArray();
        var dnsOk = current.Where(s => s.Succeeded && s.Role == TargetRole.DnsResolver).ToArray();
        var httpsFailed = current.Where(s => !s.Succeeded && s.Role == TargetRole.HttpsService).ToArray();
        var endpointFailures = current.Where(s => !s.Succeeded && s.Role == TargetRole.ExternalEndpoint).ToArray();

        if (gatewayFailed.Length >= 2 && gatewayFailed.Select(s => s.AgentId).Distinct().Count() >= 2)
            return Build(IncidentSegment.GatewayOrLan, .68, current.Where(s => !s.Succeeded).ToArray(), samples,
                ["Independent wired agents both failed their configured gateway probes."],
                ["Probe loss alone cannot establish a gateway hardware fault; inspect local links and routes."]);

        if (failedPublic.Select(s => s.TargetId).Distinct().Count() >= 2 && gatewayOk.Length > 0)
            return Build(IncidentSegment.WanOrUpstream, .72, failedPublic.Concat(httpsFailed).ToArray(), samples,
                ["At least two independent public IP targets failed while a local gateway probe succeeded.",
                 "This identifies the path beyond the tested gateway; it cannot distinguish WAN, forwarding, or upstream causes."],
                ["ICMP filtering or a shared probe limitation can resemble reachability loss."]);

        if (dnsFailed.Length > 0 && publicOk.Length > 0)
            return Build(IncidentSegment.DnsPath, .82, dnsFailed, samples,
                ["DNS probes failed while at least one public IP probe succeeded."],
                ["Only the configured DNS resolver and test name are represented."]);

        if (endpointFailures.Length > 0 && current.Any(s => s.Succeeded && s.Role == TargetRole.ExternalEndpoint))
            return Build(IncidentSegment.ExternalEndpoint, .78, endpointFailures, samples,
                ["One configured external endpoint failed while another external endpoint succeeded."],
                ["This is endpoint-specific evidence and does not indicate a network-wide outage."]);

        var failedAgents = current.Where(s => !s.Succeeded).Select(s => s.AgentId).Distinct().ToArray();
        var healthyAgents = current.Where(s => s.Succeeded).Select(s => s.AgentId).Distinct().ToArray();
        if (failedAgents.Length == 1 && healthyAgents.Length > 0 && profiles.TryGetValue(failedAgents[0], out var profile)
            && profile.ConnectionType.Contains("wifi", StringComparison.OrdinalIgnoreCase))
        {
            var affected = current.Where(s => s.AgentId == profile.Id && !s.Succeeded).ToArray();
            var throughMoca = (profile.TopologySegment ?? string.Empty).Contains("moca", StringComparison.OrdinalIgnoreCase)
                || (profile.TopologySegment ?? string.Empty).Contains("backhaul", StringComparison.OrdinalIgnoreCase);
            return Build(throughMoca ? IncidentSegment.MocaBackhaulOrAccessPoint : IncidentSegment.ClientWifi,
                throughMoca ? .64 : .62, affected, samples,
                ["A single wireless agent failed while another agent had successful probes.",
                 throughMoca ? "The configured topology associates this agent with a MoCA/backhaul segment." : "The agent profile identifies its connection as Wi-Fi."],
                ["The available probes cannot distinguish client radio, access point, backhaul, or local configuration faults."]);
        }

        return null;
    }

    private static IncidentCandidate Build(IncidentSegment segment, double confidence,
        IReadOnlyCollection<ProbeSample> affected, IReadOnlyCollection<ProbeSample> window,
        IReadOnlyList<string> support, IReadOnlyList<string> contrary)
    {
        var first = affected.Min(s => s.TimestampUtc);
        var last = affected.Max(s => s.TimestampUtc);
        var evidence = support.Select(s => new IncidentEvidence(s, "correlated probe observations", last, true)).ToArray();
        return new IncidentCandidate(segment, confidence,
            affected.Select(s => s.AgentId).Distinct().Order().ToArray(),
            affected.Select(s => s.TargetName).Distinct().Order().ToArray(), evidence, contrary,
            first, last, window.Any(s => s.IsSimulated));
    }
}
