using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nds.Core;
using Nds.Probes;

namespace Nds.Agent;

public sealed record AgentConfiguration(string AgentId, string Name, string ControllerUrl,
    string DatabasePath, string ClientCertificateThumbprint, string CertificateStore = "CurrentUser",
    IReadOnlyList<MonitorTarget>? Targets = null, ProbeOptions? Probes = null,
    int MaximumPendingBatches = 100_000, string ConnectionType = "unknown",
    string? AccessPointId = null, string? TopologySegment = null)
{
    public AgentRuntimeOptions ToRuntimeOptions() => new AgentRuntimeOptions(AgentId, Name, new Uri(ControllerUrl), DatabasePath,
        ClientCertificateThumbprint, Enum.Parse<StoreLocation>(CertificateStore, ignoreCase: true),
        Targets ?? [], Probes ?? new ProbeOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2)), MaximumPendingBatches,
        ConnectionType, AccessPointId, TopologySegment).Validate();
}

public static class AgentConfigurationFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<AgentConfiguration> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var stream = File.OpenRead(Path.GetFullPath(path));
        var configuration = await JsonSerializer.DeserializeAsync<AgentConfiguration>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidDataException("Agent configuration is empty.");
        _ = configuration.ToRuntimeOptions();
        return configuration;
    }

    public static async Task WriteTemplateAsync(AgentConfiguration configuration, string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(configuration, JsonOptions), cancellationToken).ConfigureAwait(false);
    }
}
