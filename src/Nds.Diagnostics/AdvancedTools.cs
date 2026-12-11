using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nds.Core;

namespace Nds.Diagnostics;

public sealed record PortScanRequest(string InterfaceId, IReadOnlyList<string> TargetAddresses,
    IReadOnlyList<int> Ports, bool UserAuthorized, int MaximumConcurrency = 8, TimeSpan? Timeout = null)
{
    public PortScanRequest Validate()
    {
        if (string.IsNullOrWhiteSpace(InterfaceId)) throw new ArgumentException("Choose a local network interface.", nameof(InterfaceId));
        if (!UserAuthorized) throw new InvalidOperationException("Confirm that you are authorized to test devices on this local network.");
        if (TargetAddresses is null || TargetAddresses.Count is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(TargetAddresses), "Enter between 1 and 64 local target addresses.");
        if (Ports is null || Ports.Count is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(Ports), "Enter between 1 and 32 TCP ports.");
        if (TargetAddresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != TargetAddresses.Count)
            throw new ArgumentException("Target addresses must be unique.", nameof(TargetAddresses));
        if (Ports.Any(port => port is < 1 or > 65535) || Ports.Distinct().Count() != Ports.Count)
            throw new ArgumentException("Ports must be unique values from 1 through 65535.", nameof(Ports));
        if (TargetAddresses.Count * Ports.Count > 256)
            throw new ArgumentOutOfRangeException(nameof(TargetAddresses), "One port-check run is limited to 256 TCP connection attempts.");
        if (MaximumConcurrency is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MaximumConcurrency), "Port testing concurrency is limited to eight connections.");
        var timeout = Timeout ?? TimeSpan.FromMilliseconds(700);
        if (timeout < TimeSpan.FromMilliseconds(100) || timeout > TimeSpan.FromSeconds(2))
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Each TCP connection timeout must be between 100 ms and two seconds.");
        foreach (var value in TargetAddresses)
        {
            if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork || !IsPrivateOrLinkLocal(address))
                throw new FormatException("Port checks accept only literal private or link-local IPv4 addresses on the selected interface subnet.");
        }
        return this;
    }

    internal static bool IsPrivateOrLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork &&
            (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
             bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254);
    }
}

public sealed record PortScanObservation(string Address, int Port, bool Open, double ElapsedMs);
public sealed record PortScanResult(DateTimeOffset CollectedAtUtc, string InterfaceId,
    IReadOnlyList<PortScanObservation> Observations)
{
    public IReadOnlyList<PortScanObservation> OpenPorts => Observations.Where(item => item.Open).ToArray();
}

public interface IPortConnectionProbe
{
    Task<bool> IsOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class TcpPortConnectionProbe : IPortConnectionProbe
{
    public async Task<bool> IsOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var client = new TcpClient(address.AddressFamily);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(address, port, timeoutSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }
}

/// <summary>TCP connect checks for explicitly authorized targets within a currently assigned private adapter subnet.</summary>
public sealed class AuthorizedPortScanner(INetworkInventorySource inventory, IPortConnectionProbe probe)
{
    public async Task<PortScanResult> ScanAsync(PortScanRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        var adapter = inventory.GetAdapters().SingleOrDefault(item => item.Id.Equals(request.InterfaceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The selected network interface is no longer available.");
        if (!string.Equals(adapter.Status, "Up", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected network interface is not currently up.");

        var assigned = adapter.Addresses
            .Where(item => IPAddress.TryParse(item.Address, out var address)
                && address.AddressFamily == AddressFamily.InterNetwork && PortScanRequest.IsPrivateOrLinkLocal(address)
                && item.PrefixLength is >= 8 and <= 30)
            .Select(item =>
            {
                _ = IPAddress.TryParse(item.Address, out var address);
                return (Address: address!, Range: CidrRange.TryParse($"{item.Address}/{item.PrefixLength}", out var range) ? range : (CidrRange?)null);
            })
            .Where(item => item.Range.HasValue).ToArray();
        if (assigned.Length == 0) throw new InvalidOperationException("The selected interface has no usable private IPv4 subnet.");

        var targets = request.TargetAddresses.Select(value => IPAddress.Parse(value)).ToArray();
        foreach (var target in targets)
        {
            var candidate = CidrRange.TryParse($"{target}/32", out var parsed) ? parsed : default;
            if (!assigned.Any(item => item.Range!.Value.Contains(candidate)))
                throw new InvalidOperationException($"Target {target} is outside the selected adapter's current private subnet.");
            if (assigned.Any(item => item.Address.Equals(target)))
                throw new InvalidOperationException("Port checks cannot target an IP address assigned to this computer.");
            if (assigned.Any(item => item.Range!.Value.Network == candidate.Network || item.Range.Value.LastAddress == candidate.Network))
                throw new InvalidOperationException("Subnet network and broadcast addresses cannot be port-check targets.");
        }

        var timeout = request.Timeout ?? TimeSpan.FromMilliseconds(700);
        var observations = new ConcurrentBag<PortScanObservation>();
        var attempts = targets.SelectMany(address => request.Ports.Select(port => (Address: address, Port: port)));
        await Parallel.ForEachAsync(attempts, new ParallelOptions
        {
            MaxDegreeOfParallelism = request.MaximumConcurrency,
            CancellationToken = cancellationToken
        }, async (attempt, token) =>
        {
            var started = Stopwatch.GetTimestamp();
            var open = await probe.IsOpenAsync(attempt.Address, attempt.Port, timeout, token).ConfigureAwait(false);
            observations.Add(new PortScanObservation(attempt.Address.ToString(), attempt.Port, open,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }).ConfigureAwait(false);

        return new PortScanResult(DateTimeOffset.UtcNow, adapter.Id,
            observations.OrderBy(item => item.Address, StringComparer.Ordinal).ThenBy(item => item.Port).ToArray());
    }
}

public sealed record ExternalToolExecution(bool Started, int? ExitCode, string StandardOutput,
    string StandardError, string? Error = null);

public interface IExternalToolRunner
{
    Task<ExternalToolExecution> RunAsync(string executable, IReadOnlyList<string> arguments,
        TimeSpan maximumRuntime, int maximumOutputCharacters, CancellationToken cancellationToken = default);
}

/// <summary>Runs an operator-installed tool without a shell, with bounded time, output and process-tree cleanup.</summary>
public sealed class BoundedExternalToolRunner : IExternalToolRunner
{
    public async Task<ExternalToolExecution> RunAsync(string executable, IReadOnlyList<string> arguments,
        TimeSpan maximumRuntime, int maximumOutputCharacters, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executable)) throw new ArgumentException("An executable is required.", nameof(executable));
        if (maximumRuntime <= TimeSpan.Zero || maximumRuntime > TimeSpan.FromSeconds(45))
            throw new ArgumentOutOfRangeException(nameof(maximumRuntime));
        if (maximumOutputCharacters is < 1024 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(maximumOutputCharacters));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start()) return new ExternalToolExecution(false, null, string.Empty, string.Empty, "The optional tool did not start.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or FileNotFoundException or ArgumentException)
        {
            return new ExternalToolExecution(false, null, string.Empty, string.Empty, $"The optional tool is unavailable: {ex.Message}");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(maximumRuntime);
        try
        {
            var stdout = ReadLimitedAsync(process.StandardOutput, maximumOutputCharacters, timeout.Token);
            var stderr = ReadLimitedAsync(process.StandardError, maximumOutputCharacters, timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new ExternalToolExecution(true, process.ExitCode, await stdout.ConfigureAwait(false),
                await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            return new ExternalToolExecution(true, null, string.Empty, string.Empty,
                "The optional tool exceeded its runtime limit and was stopped.");
        }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, int maximum, CancellationToken cancellationToken)
    {
        var builder = new System.Text.StringBuilder(Math.Min(maximum, 16_384));
        var buffer = new char[8192];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) return builder.ToString();
            var remaining = maximum - builder.Length;
            if (remaining > 0) builder.Append(buffer, 0, Math.Min(remaining, count));
        }
    }
}

public sealed record Iperf3Request(string Server, int Port = 5201, int DurationSeconds = 5,
    int BitrateLimitMbps = 25, bool UserAuthorized = false, string Executable = "iperf3")
{
    public Iperf3Request Validate()
    {
        if (!UserAuthorized) throw new InvalidOperationException("Confirm that you are authorized to run a bandwidth test against this server.");
        if (string.IsNullOrWhiteSpace(Server) || Server.Length > 253 || Server.StartsWith("-", StringComparison.Ordinal)
            || Server.Any(char.IsWhiteSpace) || Server.Any(char.IsControl)
            || !IPAddress.TryParse(Server, out _) && Uri.CheckHostName(Server) != UriHostNameType.Dns)
            throw new FormatException("Enter a valid IP address or DNS host name for the iPerf3 server.");
        if (Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        if (DurationSeconds is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(DurationSeconds), "A bandwidth test is limited to 30 seconds.");
        if (BitrateLimitMbps is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(BitrateLimitMbps), "The configured TCP rate limit must be between 1 and 100 Mbps.");
        if (string.IsNullOrWhiteSpace(Executable) || Executable.Length > 260 || Executable.Any(char.IsControl))
            throw new ArgumentException("Enter an iPerf3 executable name or path.", nameof(Executable));
        return this;
    }
}

public sealed record Iperf3Result(bool Available, bool Succeeded, DateTimeOffset CollectedAtUtc,
    string Server, int Port, int DurationSeconds, double? SentBitsPerSecond,
    double? ReceivedBitsPerSecond, string? Error);

/// <summary>Runs a single capped TCP stream to an explicitly approved iPerf3 server; never starts a server.</summary>
public sealed class Iperf3Client(IExternalToolRunner runner)
{
    public async Task<Iperf3Result> RunAsync(Iperf3Request request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        var arguments = new[]
        {
            "--client", request.Server, "--port", request.Port.ToString(CultureInfo.InvariantCulture),
            "--time", request.DurationSeconds.ToString(CultureInfo.InvariantCulture), "--interval", "1",
            "--connect-timeout", "3000", "--bitrate", $"{request.BitrateLimitMbps.ToString(CultureInfo.InvariantCulture)}M", "--json"
        };
        var execution = await runner.RunAsync(request.Executable, arguments,
            TimeSpan.FromSeconds(request.DurationSeconds + 8), 1_000_000, cancellationToken).ConfigureAwait(false);
        if (!execution.Started)
            return new Iperf3Result(false, false, DateTimeOffset.UtcNow, request.Server, request.Port,
                request.DurationSeconds, null, null, execution.Error ?? "iPerf3 is not available.");
        if (execution.ExitCode != 0 || execution.Error is not null)
            return new Iperf3Result(true, false, DateTimeOffset.UtcNow, request.Server, request.Port,
                request.DurationSeconds, null, null, LimitText(execution.Error ?? execution.StandardError, 1000));
        try
        {
            using var document = JsonDocument.Parse(execution.StandardOutput, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("end", out var end)
                || end.ValueKind != JsonValueKind.Object) throw new JsonException("The result has no end summary.");
            var sent = ReadRate(end, "sum_sent") ?? ReadRate(end, "sum");
            var received = ReadRate(end, "sum_received") ?? ReadRate(end, "sum");
            if (sent is null && received is null) throw new JsonException("The result has no throughput summary.");
            return new Iperf3Result(true, true, DateTimeOffset.UtcNow, request.Server, request.Port,
                request.DurationSeconds, sent, received, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new Iperf3Result(true, false, DateTimeOffset.UtcNow, request.Server, request.Port,
                request.DurationSeconds, null, null, "iPerf3 returned an unsupported or malformed JSON result.");
        }
    }

    private static double? ReadRate(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("bits_per_second", out var rate)
            || !rate.TryGetDouble(out var number) || !double.IsFinite(number) || number < 0) return null;
        return number;
    }

    private static string LimitText(string? value, int maximum) => string.IsNullOrWhiteSpace(value)
        ? "iPerf3 could not complete the test." : value.Trim()[..Math.Min(value.Trim().Length, maximum)];
}

public sealed record WifiAnalysisResult(DateTimeOffset CollectedAtUtc, WifiInterfaceSnapshot Interface,
    string Assessment);

/// <summary>Summarizes the currently connected Windows WLAN fields without treating signal strength as proof of cause.</summary>
public sealed class WifiConnectionAnalyzer(IWifiSnapshotProvider provider)
{
    public async Task<WifiAnalysisResult> AnalyzeAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await provider.CaptureAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Supported) return new WifiAnalysisResult(DateTimeOffset.UtcNow, snapshot,
            snapshot.Warning ?? "Wi-Fi status is unavailable on this platform or adapter.");
        var assessment = snapshot.State?.Equals("connected", StringComparison.OrdinalIgnoreCase) == true
            ? snapshot.SignalPercent switch
            {
                >= 75 => "Connected; reported signal level is strong. This does not measure throughput or prove the cause of an outage.",
                >= 50 => "Connected; reported signal level is moderate. This does not prove the cause of an outage.",
                >= 0 => "Connected; reported signal level is low. This alone does not prove the cause of an outage.",
                _ => "Connected; the adapter did not provide a parseable signal level."
            }
            : "The adapter is not reported as connected; this snapshot alone does not identify the fault location.";
        return new WifiAnalysisResult(DateTimeOffset.UtcNow, snapshot, assessment);
    }
}

public sealed record PacketCaptureRequest(string OutputPath, int DurationSeconds, bool UserAuthorized)
{
    public PacketCaptureRequest Validate()
    {
        if (!UserAuthorized) throw new InvalidOperationException("Confirm that you are authorized to capture traffic on this computer.");
        if (DurationSeconds is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(DurationSeconds), "A packet trace is limited to 30 seconds.");
        if (string.IsNullOrWhiteSpace(OutputPath) || !Path.IsPathFullyQualified(OutputPath)
            || !string.Equals(Path.GetExtension(OutputPath), ".etl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an absolute output path ending in .etl.", nameof(OutputPath));
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(OutputPath))))
            throw new DirectoryNotFoundException("The selected packet trace directory does not exist.");
        if (File.Exists(OutputPath)) throw new IOException("The selected packet trace file already exists; choose a new path.");
        return this;
    }
}

public sealed record PacketCaptureResult(bool Available, bool Succeeded, bool Stopped,
    bool Cancelled, DateTimeOffset StartedAtUtc, string OutputPath, string? Error);

public sealed record PacketCaptureReadiness(bool Available, string Message);

public interface IPacketCaptureEnvironment
{
    bool IsWindows { get; }
    bool IsElevated { get; }
    string? FindPktmon();
}

public sealed class SystemPacketCaptureEnvironment : IPacketCaptureEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
    }

    public string? FindPktmon()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var systemTool = Path.Combine(Environment.SystemDirectory, "pktmon.exe");
        if (File.Exists(systemTool)) return systemTool;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), "pktmon.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

/// <summary>Explicit, short Windows Packet Monitor capture; it never requests elevation or stops a pre-existing session.</summary>
public sealed class PktmonPacketCaptureService(IExternalToolRunner runner, IPacketCaptureEnvironment environment)
{
    public PacketCaptureReadiness CheckReadiness()
    {
        if (!environment.IsWindows) return new PacketCaptureReadiness(false, "Packet Monitor capture is available only on Windows.");
        if (!environment.IsElevated) return new PacketCaptureReadiness(false, "Run Network Diagnostics Studio as an administrator to start packet capture. The app will not request elevation.");
        return environment.FindPktmon() is null
            ? new PacketCaptureReadiness(false, "The Windows pktmon tool is not available on this computer.")
            : new PacketCaptureReadiness(true, "Ready. Capture is limited to 30 seconds, NICs only, 96 bytes per packet, and a 64 MB circular file.");
    }

    public async Task<PacketCaptureResult> CaptureAsync(PacketCaptureRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var startedAt = DateTimeOffset.UtcNow;
        var readiness = CheckReadiness();
        if (!readiness.Available)
            return new PacketCaptureResult(false, false, false, false, startedAt, request.OutputPath, readiness.Message);

        var executable = environment.FindPktmon()!;
        var status = await runner.RunAsync(executable, ["status"], TimeSpan.FromSeconds(5), 16_384, cancellationToken).ConfigureAwait(false);
        if (!status.Started || status.ExitCode != 0)
            return new PacketCaptureResult(true, false, false, false, startedAt, request.OutputPath,
                status.Error ?? "Could not read Packet Monitor state; capture was not started.");
        var statusText = status.StandardOutput;
        var stoppedStatus = Regex.IsMatch(statusText, @"\b(stopped|inactive|not\s+running)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!stoppedStatus && Regex.IsMatch(statusText, @"\b(running|active)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return new PacketCaptureResult(true, false, false, false, startedAt, request.OutputPath,
                "Another Packet Monitor session is already active. Stop or coordinate with its owner before starting a new capture.");
        if (!stoppedStatus)
            return new PacketCaptureResult(true, false, false, false, startedAt, request.OutputPath,
                "Packet Monitor state was not recognizable; capture was not started to avoid interfering with another session.");

        cancellationToken.ThrowIfCancellationRequested();
        var start = await runner.RunAsync(executable,
            ["start", "--capture", "--comp", "nics", "--pkt-size", "96", "--file-name", Path.GetFullPath(request.OutputPath),
             "--file-size", "64", "--log-mode", "circular"], TimeSpan.FromSeconds(8), 16_384, cancellationToken).ConfigureAwait(false);
        if (!start.Started || start.ExitCode != 0)
            return new PacketCaptureResult(true, false, false, false, startedAt, request.OutputPath,
                LimitError(start.Error ?? start.StandardError, "Packet Monitor could not start. Administrator privileges or an available driver may be required."));

        var cancelled = false;
        string? error = null;
        var stopConfirmed = false;
        try { await Task.Delay(TimeSpan.FromSeconds(request.DurationSeconds), cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { cancelled = true; }
        finally
        {
            var stop = await runner.RunAsync(executable, ["stop"], TimeSpan.FromSeconds(8), 16_384, CancellationToken.None).ConfigureAwait(false);
            stopConfirmed = stop.Started && stop.ExitCode == 0;
            if (!stopConfirmed)
                error = LimitError(stop.Error ?? stop.StandardError, "Packet Monitor did not confirm that capture stopped. Check pktmon status before another capture.");
        }

        var outputExists = File.Exists(request.OutputPath);
        if (!outputExists && error is null) error = "Packet Monitor stopped, but the selected ETL output file was not found.";
        return new PacketCaptureResult(true, stopConfirmed && outputExists, stopConfirmed, cancelled, startedAt,
            request.OutputPath, error);
    }

    private static string LimitError(string? value, string fallback)
    {
        var result = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return result[..Math.Min(result.Length, 1000)];
    }
}
