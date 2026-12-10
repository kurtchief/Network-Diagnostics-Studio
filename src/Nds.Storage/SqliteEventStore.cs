using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nds.Core;

namespace Nds.Storage;

/// <summary>SQLite event store with WAL, a schema version, bounded waits, idempotent inserts, and retention.</summary>
public sealed class SqliteEventStore : IEventStore
{
    private const int SchemaVersion = 5;
    private readonly string _connectionString;
    private readonly int _busyTimeoutMs;
    private readonly SemaphoreSlim _migrationLock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public SqliteEventStore(string databasePath, TimeSpan? busyTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var requestedTimeout = busyTimeout ?? TimeSpan.FromSeconds(5);
        if (requestedTimeout <= TimeSpan.Zero || requestedTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(busyTimeout), "Database busy timeout must be from 1 ms through 60 seconds.");
        _busyTimeoutMs = (int)requestedTimeout.TotalMilliseconds;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = Math.Max(1, (int)Math.Ceiling(requestedTimeout.TotalSeconds))
        }.ToString();
        DatabasePath = fullPath;
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _migrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;", cancellationToken)
                .ConfigureAwait(false);
            var version = await ScalarIntAsync(connection, "PRAGMA user_version;", cancellationToken).ConfigureAwait(false);
            if (version > SchemaVersion) throw new InvalidOperationException($"Database schema {version} is newer than supported schema {SchemaVersion}.");
            if (version == 0)
            {
                await using var transaction = connection.BeginTransaction();
                await ExecuteAsync(connection, SchemaV1, cancellationToken, transaction).ConfigureAwait(false);
                await ExecuteAsync(connection, "PRAGMA user_version=1;", cancellationToken, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 1;
            }
            if (version == 1)
            {
                await using var transaction = connection.BeginTransaction();
                await ExecuteAsync(connection, SchemaV2, cancellationToken, transaction).ConfigureAwait(false);
                await ExecuteAsync(connection, "PRAGMA user_version=2;", cancellationToken, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 2;
            }
            if (version == 2)
            {
                await using var transaction = connection.BeginTransaction();
                await ExecuteAsync(connection, SchemaV3, cancellationToken, transaction).ConfigureAwait(false);
                await ExecuteAsync(connection, "PRAGMA user_version=3;", cancellationToken, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 3;
            }
            if (version == 3)
            {
                await using var transaction = connection.BeginTransaction();
                await ExecuteAsync(connection, SchemaV4, cancellationToken, transaction).ConfigureAwait(false);
                await ExecuteAsync(connection, "PRAGMA user_version=4;", cancellationToken, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 4;
            }
            if (version == 4)
            {
                await using var transaction = connection.BeginTransaction();
                await ExecuteAsync(connection, SchemaV5, cancellationToken, transaction).ConfigureAwait(false);
                await ExecuteAsync(connection, $"PRAGMA user_version={SchemaVersion};", cancellationToken, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { _migrationLock.Release(); }
    }

    public async Task SaveSampleAsync(ProbeSample sample, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sample);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO telemetry_samples
            (id, agent_id, target_id, target_name, probe_kind, target_role, timestamp_utc, succeeded,
             latency_ms, error_code, error_message, is_simulated, topology_segment, reported_timestamp_utc)
            VALUES ($id, $agent, $target, $name, $kind, $role, $time, $ok, $latency, $code, $message, $simulated, $segment, $reported);
            """;
        command.Parameters.AddWithValue("$id", sample.Id.ToString("D"));
        command.Parameters.AddWithValue("$agent", sample.AgentId);
        command.Parameters.AddWithValue("$target", sample.TargetId);
        command.Parameters.AddWithValue("$name", sample.TargetName);
        command.Parameters.AddWithValue("$kind", sample.Kind.ToString());
        command.Parameters.AddWithValue("$role", sample.Role.ToString());
        command.Parameters.AddWithValue("$time", Utc(sample.TimestampUtc));
        command.Parameters.AddWithValue("$ok", sample.Succeeded ? 1 : 0);
        command.Parameters.AddWithValue("$latency", (object?)sample.LatencyMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$code", (object?)sample.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$message", (object?)sample.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$simulated", sample.IsSimulated ? 1 : 0);
        command.Parameters.AddWithValue("$segment", (object?)sample.TopologySegment ?? DBNull.Value);
        command.Parameters.AddWithValue("$reported", sample.AgentReportedTimestampUtc is { } reported ? Utc(reported) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ProbeSample>> GetSamplesAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        if (toUtc < fromUtc) throw new ArgumentException("End time must be after start time.", nameof(toUtc));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, agent_id, target_id, target_name, probe_kind, target_role, timestamp_utc, succeeded, latency_ms, error_code, error_message, is_simulated, topology_segment, reported_timestamp_utc FROM telemetry_samples WHERE timestamp_utc >= $from AND timestamp_utc <= $to ORDER BY timestamp_utc;";
        command.Parameters.AddWithValue("$from", Utc(fromUtc));
        command.Parameters.AddWithValue("$to", Utc(toUtc));
        var result = new List<ProbeSample>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ProbeSample(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                Enum.Parse<ProbeKind>(reader.GetString(4)), Enum.Parse<TargetRole>(reader.GetString(5)), ParseUtc(reader.GetString(6)),
                reader.GetInt32(7) != 0, reader.IsDBNull(8) ? null : reader.GetDouble(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11) != 0, reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : ParseUtc(reader.GetString(13))));
        }
        return result;
    }

    public async Task<IReadOnlyList<ProbeSample>> GetRecentSamplesAsync(int limit = 500,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,agent_id,target_id,target_name,probe_kind,target_role,timestamp_utc,succeeded,latency_ms,error_code,error_message,is_simulated,topology_segment,reported_timestamp_utc FROM telemetry_samples ORDER BY timestamp_utc DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<ProbeSample>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new ProbeSample(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                Enum.Parse<ProbeKind>(reader.GetString(4)), Enum.Parse<TargetRole>(reader.GetString(5)), ParseUtc(reader.GetString(6)),
                reader.GetInt32(7) != 0, reader.IsDBNull(8) ? null : reader.GetDouble(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt32(11) != 0, reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : ParseUtc(reader.GetString(13))));
        return result;
    }

    public async Task SaveIncidentAsync(IncidentRecord incident, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO incidents(id, started_utc, ended_utc, state, segment, confidence, payload_json, updated_utc) VALUES($id,$start,$end,$state,$segment,$confidence,$payload,$updated) ON CONFLICT(id) DO UPDATE SET ended_utc=excluded.ended_utc, state=excluded.state, confidence=excluded.confidence, payload_json=excluded.payload_json, updated_utc=excluded.updated_utc;";
        command.Parameters.AddWithValue("$id", incident.Id.ToString("D"));
        command.Parameters.AddWithValue("$start", Utc(incident.Analysis.StartedUtc));
        command.Parameters.AddWithValue("$end", Utc(incident.Analysis.EndedUtc));
        command.Parameters.AddWithValue("$state", incident.State.ToString());
        command.Parameters.AddWithValue("$segment", incident.Analysis.Segment.ToString());
        command.Parameters.AddWithValue("$confidence", incident.Analysis.Confidence);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(incident, _jsonOptions));
        command.Parameters.AddWithValue("$updated", Utc(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM incident_samples WHERE incident_id=$id;";
            delete.Parameters.AddWithValue("$id", incident.Id.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var snapshot in incident.ContextSnapshots ?? [])
        {
            await using var snapshotCommand = connection.CreateCommand();
            snapshotCommand.Transaction = transaction;
            snapshotCommand.CommandText = "INSERT OR IGNORE INTO incident_samples(incident_id,sample_id,phase) VALUES($incident,$sample,$phase);";
            snapshotCommand.Parameters.AddWithValue("$incident", incident.Id.ToString("D"));
            snapshotCommand.Parameters.AddWithValue("$sample", snapshot.Sample.Id.ToString("D"));
            snapshotCommand.Parameters.AddWithValue("$phase", snapshot.Phase.ToString());
            await snapshotCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<IncidentRecord>> GetIncidentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM incidents ORDER BY started_utc DESC;";
        var result = new List<IncidentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (JsonSerializer.Deserialize<IncidentRecord>(reader.GetString(0), _jsonOptions) is { } incident) result.Add(incident);
        return result;
    }

    public async Task SaveDeviceAsync(DeviceProfile device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (string.IsNullOrWhiteSpace(device.Id) || string.IsNullOrWhiteSpace(device.Name) || string.IsNullOrWhiteSpace(device.Kind))
            throw new ArgumentException("Device ID, name, and type are required.", nameof(device));
        var macAddress = device.MacAddress;
        if (macAddress is not null)
        {
            if (!MacAddress.TryNormalize(macAddress, out var normalized)) throw new FormatException("The device MAC address is invalid.");
            macAddress = normalized;
        }
        var ipAddress = device.IpAddress;
        if (ipAddress is not null)
        {
            if (!System.Net.IPAddress.TryParse(ipAddress, out var parsedAddress)) throw new FormatException("The device IP address is invalid.");
            ipAddress = parsedAddress.ToString();
        }
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO devices(id,name,kind,parent_id,topology_segment,is_manual,ip_address,mac_address,manufacturer,connection_type,is_discovered,updated_utc) VALUES($id,$name,$kind,$parent,$segment,$manual,$ip,$mac,$manufacturer,$connection,$discovered,$updated) ON CONFLICT(id) DO UPDATE SET name=excluded.name,kind=excluded.kind,parent_id=excluded.parent_id,topology_segment=excluded.topology_segment,is_manual=excluded.is_manual,ip_address=excluded.ip_address,mac_address=excluded.mac_address,manufacturer=excluded.manufacturer,connection_type=excluded.connection_type,is_discovered=excluded.is_discovered,updated_utc=excluded.updated_utc;";
        command.Parameters.AddWithValue("$id", device.Id);
        command.Parameters.AddWithValue("$name", device.Name);
        command.Parameters.AddWithValue("$kind", device.Kind);
        command.Parameters.AddWithValue("$parent", (object?)device.ParentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$segment", (object?)device.TopologySegment ?? DBNull.Value);
        command.Parameters.AddWithValue("$manual", device.IsManuallyAdded ? 1 : 0);
        command.Parameters.AddWithValue("$ip", (object?)ipAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("$mac", (object?)macAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("$manufacturer", (object?)device.Manufacturer ?? DBNull.Value);
        command.Parameters.AddWithValue("$connection", (object?)device.ConnectionType ?? DBNull.Value);
        command.Parameters.AddWithValue("$discovered", device.IsDiscovered ? 1 : 0);
        command.Parameters.AddWithValue("$updated", Utc(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DeviceProfile>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,name,kind,parent_id,topology_segment,is_manual,ip_address,mac_address,manufacturer,connection_type,is_discovered FROM devices ORDER BY name COLLATE NOCASE;";
        var devices = new List<DeviceProfile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            devices.Add(new DeviceProfile(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5) != 0, reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetInt32(10) != 0));
        return devices;
    }

    public async Task<bool> DeleteDeviceAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using (var children = connection.CreateCommand())
        {
            children.Transaction = transaction;
            children.CommandText = "SELECT EXISTS(SELECT 1 FROM devices WHERE parent_id=$id);";
            children.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt32(await children.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
                throw new InvalidOperationException("Move or remove child devices before deleting this device.");
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM devices WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    public async Task SaveAgentAsync(AgentRecord agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent.Name);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO agents(id,name,identity_thumbprint,last_seen_utc,clock_skew_ms,status,connection_type,access_point_id,topology_segment,updated_utc) VALUES($id,$name,$thumb,$seen,$skew,$status,$connection,$ap,$segment,$updated) ON CONFLICT(id) DO UPDATE SET name=excluded.name,identity_thumbprint=excluded.identity_thumbprint,last_seen_utc=excluded.last_seen_utc,clock_skew_ms=excluded.clock_skew_ms,status=excluded.status,connection_type=excluded.connection_type,access_point_id=excluded.access_point_id,topology_segment=excluded.topology_segment,updated_utc=excluded.updated_utc;";
        command.Parameters.AddWithValue("$id", agent.Id);
        command.Parameters.AddWithValue("$name", agent.Name);
        command.Parameters.AddWithValue("$thumb", (object?)agent.IdentityThumbprint ?? DBNull.Value);
        command.Parameters.AddWithValue("$seen", agent.LastSeenUtc is { } seen ? Utc(seen) : DBNull.Value);
        command.Parameters.AddWithValue("$skew", (object?)agent.ClockSkewMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", agent.Status);
        command.Parameters.AddWithValue("$connection", agent.ConnectionType);
        command.Parameters.AddWithValue("$ap", (object?)agent.AccessPointId ?? DBNull.Value);
        command.Parameters.AddWithValue("$segment", (object?)agent.TopologySegment ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", Utc(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentRecord>> GetAgentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,name,identity_thumbprint,last_seen_utc,clock_skew_ms,status,connection_type,access_point_id,topology_segment FROM agents ORDER BY name COLLATE NOCASE;";
        var records = new List<AgentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            records.Add(new AgentRecord(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : ParseUtc(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetDouble(4),
                reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        return records;
    }

    public async Task<bool> DeleteAgentAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agents WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>Stores local telemetry and its upload batch in one transaction before network delivery.</summary>
    public async Task<Guid> SaveAgentSamplesAndEnqueueAsync(IReadOnlyList<ProbeSample> samples,
        int maximumPendingBatches = 100_000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(samples));
        if (maximumPendingBatches is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maximumPendingBatches));
        var agentId = samples[0].AgentId;
        if (string.IsNullOrWhiteSpace(agentId) || samples.Any(sample => !string.Equals(sample.AgentId, agentId, StringComparison.Ordinal)))
            throw new ArgumentException("An outbox batch must contain samples from one agent.", nameof(samples));
        var createdUtc = DateTimeOffset.UtcNow;
        var batchId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new AgentOutboxBatch(batchId, agentId, createdUtc, samples), _jsonOptions);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        await using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT COUNT(*) FROM agent_outbox;";
            var pending = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (pending >= maximumPendingBatches) throw new InvalidOperationException("The durable agent outbox reached its configured batch limit; local monitoring samples remain stored.");
        }
        foreach (var sample in samples)
            await InsertTelemetrySampleAsync(connection, transaction, sample, cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO agent_outbox(id,created_utc,payload_json,attempt_count) VALUES($id,$created,$payload,0);";
            command.Parameters.AddWithValue("$id", batchId.ToString("D"));
            command.Parameters.AddWithValue("$created", Utc(createdUtc));
            command.Parameters.AddWithValue("$payload", payload);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return batchId;
    }

    /// <summary>Accepts a unique remote batch, preserving reported timestamps and storing skew-aligned samples atomically.</summary>
    public async Task<bool> AcceptAgentBatchAsync(AgentSyncBatch batch, DateTimeOffset receivedUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.Validate();
        var skew = batch.ClockSkewMs;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        int inserted;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT OR IGNORE INTO agent_received_batches(batch_id,agent_id,created_utc,received_utc,sample_count,clock_skew_ms,payload_json,analysis_processed) VALUES($batch,$agent,$created,$received,$count,$skew,$payload,0);";
            command.Parameters.AddWithValue("$batch", batch.BatchId.ToString("D"));
            command.Parameters.AddWithValue("$agent", batch.AgentId);
            command.Parameters.AddWithValue("$created", Utc(batch.CreatedUtc));
            command.Parameters.AddWithValue("$received", Utc(receivedUtc));
            command.Parameters.AddWithValue("$count", batch.Samples.Count);
            command.Parameters.AddWithValue("$skew", (object?)skew ?? DBNull.Value);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(batch, _jsonOptions));
            inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (inserted == 0)
        {
            await using var owner = connection.CreateCommand();
            owner.Transaction = transaction;
            owner.CommandText = "SELECT agent_id FROM agent_received_batches WHERE batch_id=$batch;";
            owner.Parameters.AddWithValue("$batch", batch.BatchId.ToString("D"));
            var originalAgent = await owner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (!string.Equals(originalAgent, batch.AgentId, StringComparison.Ordinal))
                throw new InvalidOperationException("A duplicate batch identifier was submitted by a different agent.");
        }
        else
        {
            var offset = skew is { } value ? TimeSpan.FromMilliseconds(value) : TimeSpan.Zero;
            foreach (var reportedSample in batch.Samples)
            {
                var aligned = skew is null ? reportedSample : reportedSample with
                {
                    TimestampUtc = reportedSample.TimestampUtc - offset,
                    AgentReportedTimestampUtc = reportedSample.TimestampUtc
                };
                await InsertTelemetrySampleAsync(connection, transaction, aligned, cancellationToken).ConfigureAwait(false);
            }
        }
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE agents SET last_seen_utc=$seen,clock_skew_ms=$skew,status='connected',updated_utc=$updated WHERE id=$id;";
            update.Parameters.AddWithValue("$seen", Utc(receivedUtc));
            update.Parameters.AddWithValue("$skew", (object?)skew ?? DBNull.Value);
            update.Parameters.AddWithValue("$updated", Utc(receivedUtc));
            update.Parameters.AddWithValue("$id", batch.AgentId);
            var updated = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updated != 1) throw new InvalidOperationException("The authenticated agent is not enrolled in the controller store.");
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return inserted == 0;
    }

    public async Task<IReadOnlyList<AgentSyncBatch>> GetUnprocessedAgentBatchesAsync(int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM agent_received_batches WHERE analysis_processed=0 ORDER BY received_utc LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);
        var batches = new List<AgentSyncBatch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var batch = JsonSerializer.Deserialize<AgentSyncBatch>(reader.GetString(0), _jsonOptions);
            if (batch is not null) batches.Add(batch);
        }
        return batches;
    }

    public async Task MarkAgentBatchAnalyzedAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE agent_received_batches SET analysis_processed=1 WHERE batch_id=$batch;";
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveDiagnosticAsync(DiagnosticRecord diagnostic, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO diagnostics(id,incident_id,kind,timestamp_utc,source,payload_json) VALUES($id,$incident,$kind,$time,$source,$payload);";
        command.Parameters.AddWithValue("$id", diagnostic.Id.ToString("D"));
        command.Parameters.AddWithValue("$incident", diagnostic.IncidentId is { } incidentId ? incidentId.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$kind", diagnostic.Kind);
        command.Parameters.AddWithValue("$time", Utc(diagnostic.TimestampUtc));
        command.Parameters.AddWithValue("$source", diagnostic.Source);
        command.Parameters.AddWithValue("$payload", diagnostic.PayloadJson);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DiagnosticRecord>> GetDiagnosticsForIncidentAsync(Guid incidentId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,incident_id,kind,timestamp_utc,source,payload_json FROM diagnostics WHERE incident_id=$incident ORDER BY timestamp_utc;";
        command.Parameters.AddWithValue("$incident", incidentId.ToString("D"));
        var records = new List<DiagnosticRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            records.Add(new DiagnosticRecord(Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                reader.GetString(2), ParseUtc(reader.GetString(3)), reader.GetString(4), reader.GetString(5)));
        return records;
    }

    public async Task SaveConfigurationAsync(string key, string valueJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(valueJson);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO configuration(key,value_json,updated_utc) VALUES($key,$value,$updated) ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json,updated_utc=excluded.updated_utc;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", valueJson);
        command.Parameters.AddWithValue("$updated", Utc(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetConfigurationAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value_json FROM configuration WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    public async Task EnqueueAgentBatchAsync(Guid id, DateTimeOffset createdUtc, string payloadJson,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO agent_outbox(id,created_utc,payload_json,attempt_count) VALUES($id,$created,$payload,0);";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$created", Utc(createdUtc));
        command.Parameters.AddWithValue("$payload", payloadJson);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<(Guid Id, DateTimeOffset CreatedUtc, string PayloadJson, int Attempts)>>
        GetPendingAgentBatchesAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,created_utc,payload_json,attempt_count FROM agent_outbox WHERE next_attempt_utc IS NULL OR next_attempt_utc <= $now ORDER BY created_utc LIMIT $limit;";
        command.Parameters.AddWithValue("$now", Utc(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$limit", limit);
        var rows = new List<(Guid, DateTimeOffset, string, int)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add((Guid.Parse(reader.GetString(0)), ParseUtc(reader.GetString(1)), reader.GetString(2), reader.GetInt32(3)));
        return rows;
    }

    public async Task<int> GetAgentOutboxCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM agent_outbox;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task MarkAgentBatchDeliveredAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_outbox WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkAgentBatchFailedAsync(Guid id, int attempts, string errorCode,
        CancellationToken cancellationToken = default)
    {
        var backoff = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Clamp(attempts, 0, 8))));
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE agent_outbox SET attempt_count=$attempts,next_attempt_utc=$next,last_error_code=$error WHERE id=$id;";
        command.Parameters.AddWithValue("$attempts", attempts);
        command.Parameters.AddWithValue("$next", Utc(DateTimeOffset.UtcNow + backoff));
        command.Parameters.AddWithValue("$error", errorCode);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PruneSamplesAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM telemetry_samples WHERE timestamp_utc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", Utc(olderThanUtc));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplyRetentionAsync(DateTimeOffset nowUtc, RetentionPolicy? policy = null,
        CancellationToken cancellationToken = default)
    {
        var retention = (policy ?? RetentionPolicy.Default).Validate();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();
        var sampleCutoff = Utc(nowUtc - retention.SampleAge);
        var incidentCutoff = Utc(nowUtc - retention.IncidentAge);
        var diagnosticCutoff = Utc(nowUtc - retention.DiagnosticAge);

        await ExecuteAsync(connection, "DELETE FROM incident_samples WHERE sample_id IN (SELECT id FROM telemetry_samples WHERE timestamp_utc < $cutoff);",
            cancellationToken, transaction, ("$cutoff", sampleCutoff)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM telemetry_samples WHERE timestamp_utc < $cutoff;", cancellationToken,
            transaction, ("$cutoff", sampleCutoff)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM telemetry_samples WHERE id IN (SELECT id FROM telemetry_samples ORDER BY timestamp_utc DESC LIMIT -1 OFFSET $limit);",
            cancellationToken, transaction, ("$limit", retention.MaxTelemetryRows)).ConfigureAwait(false);

        await ExecuteAsync(connection, "DELETE FROM incident_samples WHERE incident_id IN (SELECT id FROM incidents WHERE state='Resolved' AND ended_utc < $cutoff);",
            cancellationToken, transaction, ("$cutoff", incidentCutoff)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM incidents WHERE state='Resolved' AND ended_utc < $cutoff;", cancellationToken,
            transaction, ("$cutoff", incidentCutoff)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM incident_samples WHERE incident_id IN (SELECT id FROM incidents WHERE state='Resolved' ORDER BY started_utc DESC LIMIT -1 OFFSET $limit);",
            cancellationToken, transaction, ("$limit", retention.MaxResolvedIncidents)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM incidents WHERE state='Resolved' AND id IN (SELECT id FROM incidents WHERE state='Resolved' ORDER BY started_utc DESC LIMIT -1 OFFSET $limit);",
            cancellationToken, transaction, ("$limit", retention.MaxResolvedIncidents)).ConfigureAwait(false);

        await ExecuteAsync(connection, "DELETE FROM diagnostics WHERE timestamp_utc < $cutoff;", cancellationToken,
            transaction, ("$cutoff", diagnosticCutoff)).ConfigureAwait(false);
        await ExecuteAsync(connection, "DELETE FROM diagnostics WHERE id IN (SELECT id FROM diagnostics ORDER BY timestamp_utc DESC LIMIT -1 OFFSET $limit);",
            cancellationToken, transaction, ("$limit", retention.MaxDiagnostics)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateBackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        await using var source = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var destination = Path.GetFullPath(destinationPath);
        if (string.Equals(destination, DatabasePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Backup destination must differ from the active database.", nameof(destinationPath));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var target = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 10
        }.ToString());
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        source.BackupDatabase(target);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, $"PRAGMA foreign_keys=ON; PRAGMA busy_timeout={_busyTimeoutMs};", cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task InsertTelemetrySampleAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProbeSample sample, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO telemetry_samples(id,agent_id,target_id,target_name,probe_kind,target_role,timestamp_utc,succeeded,latency_ms,error_code,error_message,is_simulated,topology_segment,reported_timestamp_utc) VALUES($id,$agent,$target,$name,$kind,$role,$time,$ok,$latency,$code,$message,$simulated,$segment,$reported);";
        command.Parameters.AddWithValue("$id", sample.Id.ToString("D"));
        command.Parameters.AddWithValue("$agent", sample.AgentId);
        command.Parameters.AddWithValue("$target", sample.TargetId);
        command.Parameters.AddWithValue("$name", sample.TargetName);
        command.Parameters.AddWithValue("$kind", sample.Kind.ToString());
        command.Parameters.AddWithValue("$role", sample.Role.ToString());
        command.Parameters.AddWithValue("$time", Utc(sample.TimestampUtc));
        command.Parameters.AddWithValue("$ok", sample.Succeeded ? 1 : 0);
        command.Parameters.AddWithValue("$latency", (object?)sample.LatencyMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$code", (object?)sample.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$message", (object?)sample.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$simulated", sample.IsSimulated ? 1 : 0);
        command.Parameters.AddWithValue("$segment", (object?)sample.TopologySegment ?? DBNull.Value);
        command.Parameters.AddWithValue("$reported", sample.AgentReportedTimestampUtc is { } reported ? Utc(reported) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken,
        SqliteTransaction? transaction = null, (string Name, object Value)? parameter = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (parameter is { } pair) command.Parameters.AddWithValue(pair.Name, pair.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ScalarIntAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseUtc(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private const string SchemaV1 = """
        CREATE TABLE telemetry_samples (
            id TEXT PRIMARY KEY, agent_id TEXT NOT NULL, target_id TEXT NOT NULL, target_name TEXT NOT NULL,
            probe_kind TEXT NOT NULL, target_role TEXT NOT NULL, timestamp_utc TEXT NOT NULL, succeeded INTEGER NOT NULL,
            latency_ms REAL NULL, error_code TEXT NULL, error_message TEXT NULL, is_simulated INTEGER NOT NULL DEFAULT 0,
            topology_segment TEXT NULL);
        CREATE INDEX ix_samples_time ON telemetry_samples(timestamp_utc);
        CREATE INDEX ix_samples_agent_time ON telemetry_samples(agent_id,timestamp_utc);
        CREATE TABLE incidents (id TEXT PRIMARY KEY, started_utc TEXT NOT NULL, ended_utc TEXT NOT NULL,
            state TEXT NOT NULL, segment TEXT NOT NULL, confidence REAL NOT NULL, payload_json TEXT NOT NULL,
            updated_utc TEXT NOT NULL);
        CREATE INDEX ix_incidents_start ON incidents(started_utc);
        CREATE TABLE incident_samples (incident_id TEXT NOT NULL, sample_id TEXT NOT NULL, phase TEXT NOT NULL,
            PRIMARY KEY(incident_id,sample_id));
        CREATE TABLE devices (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, parent_id TEXT NULL,
            topology_segment TEXT NULL, is_manual INTEGER NOT NULL, updated_utc TEXT NOT NULL);
        CREATE TABLE agents (id TEXT PRIMARY KEY, name TEXT NOT NULL, identity_thumbprint TEXT NULL,
            last_seen_utc TEXT NULL, clock_skew_ms REAL NULL, updated_utc TEXT NOT NULL);
        CREATE TABLE diagnostics (id TEXT PRIMARY KEY, incident_id TEXT NULL, kind TEXT NOT NULL,
            timestamp_utc TEXT NOT NULL, source TEXT NOT NULL, payload_json TEXT NOT NULL);
        CREATE TABLE configuration (key TEXT PRIMARY KEY, value_json TEXT NOT NULL, updated_utc TEXT NOT NULL);
        CREATE TABLE agent_outbox (id TEXT PRIMARY KEY, created_utc TEXT NOT NULL, payload_json TEXT NOT NULL,
            attempt_count INTEGER NOT NULL DEFAULT 0, next_attempt_utc TEXT NULL, last_error_code TEXT NULL);
        """;

    private const string SchemaV2 = """
        ALTER TABLE devices ADD COLUMN ip_address TEXT NULL;
        ALTER TABLE devices ADD COLUMN mac_address TEXT NULL;
        ALTER TABLE devices ADD COLUMN manufacturer TEXT NULL;
        ALTER TABLE devices ADD COLUMN connection_type TEXT NULL;
        """;

    private const string SchemaV3 = """
        ALTER TABLE devices ADD COLUMN is_discovered INTEGER NOT NULL DEFAULT 0;
        """;

    private const string SchemaV4 = """
        ALTER TABLE telemetry_samples ADD COLUMN reported_timestamp_utc TEXT NULL;
        ALTER TABLE agents ADD COLUMN status TEXT NOT NULL DEFAULT 'trusted';
        CREATE UNIQUE INDEX ux_agents_identity_thumbprint ON agents(identity_thumbprint) WHERE identity_thumbprint IS NOT NULL;
        CREATE TABLE agent_received_batches (
            batch_id TEXT PRIMARY KEY, agent_id TEXT NOT NULL, created_utc TEXT NOT NULL,
            received_utc TEXT NOT NULL, sample_count INTEGER NOT NULL, clock_skew_ms REAL NULL);
        CREATE INDEX ix_received_batches_agent_time ON agent_received_batches(agent_id,received_utc);
        """;

    private const string SchemaV5 = """
        ALTER TABLE agents ADD COLUMN connection_type TEXT NOT NULL DEFAULT 'unknown';
        ALTER TABLE agents ADD COLUMN access_point_id TEXT NULL;
        ALTER TABLE agents ADD COLUMN topology_segment TEXT NULL;
        ALTER TABLE agent_received_batches ADD COLUMN payload_json TEXT NOT NULL DEFAULT '{}';
        ALTER TABLE agent_received_batches ADD COLUMN analysis_processed INTEGER NOT NULL DEFAULT 0;
        """;
}
