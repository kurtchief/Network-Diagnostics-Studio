namespace Nds.Storage;

public sealed record RetentionPolicy(TimeSpan SampleAge, TimeSpan IncidentAge, TimeSpan DiagnosticAge,
    int MaxTelemetryRows = 2_000_000, int MaxResolvedIncidents = 20_000, int MaxDiagnostics = 100_000)
{
    public static RetentionPolicy Default { get; } = new(TimeSpan.FromDays(30), TimeSpan.FromDays(365), TimeSpan.FromDays(90));

    public RetentionPolicy Validate()
    {
        if (SampleAge <= TimeSpan.Zero || IncidentAge <= TimeSpan.Zero || DiagnosticAge <= TimeSpan.Zero
            || MaxTelemetryRows is < 1_000 or > 50_000_000 || MaxResolvedIncidents is < 100 or > 1_000_000
            || MaxDiagnostics is < 100 or > 5_000_000)
            throw new ArgumentOutOfRangeException(nameof(SampleAge), "Retention ages and row limits are outside safe bounds.");
        return this;
    }
}
