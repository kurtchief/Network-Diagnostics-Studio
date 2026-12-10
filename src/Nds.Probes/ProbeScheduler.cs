using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Nds.Core;

namespace Nds.Probes;

public sealed class ProbeScheduler(IEnumerable<IProbe> probes) : IProbeScheduler
{
    private readonly IReadOnlyDictionary<ProbeKind, IProbe> _probes = probes.ToDictionary(p => p.Kind);

    public async IAsyncEnumerable<ProbeSample> RunAsync(IReadOnlyCollection<MonitorTarget> targets,
        ProbeOptions options, string agentId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        options.Validate();
        foreach (var target in targets.Where(t => t.Enabled)) target.Validate();
        var enabled = targets.Where(t => t.Enabled).ToArray();
        var channel = Channel.CreateBounded<ProbeSample>(new BoundedChannelOptions(Math.Max(16, enabled.Length * 2))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        using var concurrency = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
        var workers = enabled.Select(target => RunTargetAsync(target)).ToArray();
        var completion = CompleteWriterAsync();

        await foreach (var sample in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return sample;
        await completion.ConfigureAwait(false);

        async Task CompleteWriterAsync()
        {
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception) { /* target failures are converted into result samples in their worker */ }
            finally { channel.Writer.TryComplete(); }
        }

        async Task RunTargetAsync(MonitorTarget target)
        {
            var failures = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                ProbeResult result;
                var start = DateTimeOffset.UtcNow;
                try
                {
                    await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        result = _probes.TryGetValue(target.Kind, out var probe)
                            ? await probe.ExecuteAsync(target, options.Timeout, cancellationToken).ConfigureAwait(false)
                            : ProbeResult.Failure("probe_unavailable", $"No {target.Kind} probe is registered.");
                    }
                    finally { concurrency.Release(); }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception ex) { result = ProbeResult.Failure("probe_exception", ex.Message); }

                var sample = ProbeSample.Create(target, agentId, start, result.Succeeded, result.LatencyMs,
                    result.ErrorCode, result.ErrorMessage);
                await channel.Writer.WriteAsync(sample, cancellationToken).ConfigureAwait(false);
                failures = result.Succeeded ? 0 : Math.Min(failures + 1, options.FailureBackoffLimit);
                var multiplier = Math.Pow(2, failures);
                var delayTicks = (long)Math.Min(options.Interval.Ticks * multiplier,
                    options.Interval.Ticks * Math.Pow(2, options.FailureBackoffLimit));
                var delay = TimeSpan.FromTicks(delayTicks);
                var jitter = options.Jitter ?? TimeSpan.Zero;
                if (jitter > TimeSpan.Zero)
                {
                    var offset = Random.Shared.NextInt64(-jitter.Ticks, jitter.Ticks + 1);
                    delay = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(10).Ticks, delay.Ticks + offset));
                }
                try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
        }
    }
}

public static class DefaultProbeSet
{
    public static IReadOnlyList<IProbe> Create() => [new IcmpProbe(), new DnsProbe(), new TcpProbe(), new HttpsProbe()];
}
