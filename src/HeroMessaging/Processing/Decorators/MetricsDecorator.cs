using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Metrics;
using HeroMessaging.Abstractions.Processing;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that collects metrics about message processing
/// </summary>
public class MetricsDecorator(IMessageProcessor inner, IMetricsCollector metricsCollector, TimeProvider timeProvider) : MessageProcessorDecorator(inner)
{
    private static readonly ConcurrentDictionary<Type, MetricNames> MetricNameCache = new();

    private readonly IMetricsCollector _metricsCollector = metricsCollector;
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <summary>
    /// Executes process async.
    /// </summary>
    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        var messageType = message.GetType();
        var names = MetricNameCache.TryGetValue(messageType, out var cached)
            ? cached
            : MetricNameCache.GetOrAdd(messageType, static type => new MetricNames(type.Name));
        var startTime = _timeProvider.GetTimestamp();

        _metricsCollector.IncrementCounter(names.Started);

        ValueTask<ProcessingResult> pending;
        try
        {
            pending = _inner.ProcessAsync(message, context, cancellationToken);
        }
        catch (Exception)
        {
            var duration = _timeProvider.GetElapsedTime(startTime);
            _metricsCollector.IncrementCounter(names.Exceptions);
            _metricsCollector.RecordDuration(names.Duration, duration);
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            RecordOutcome(names, context, startTime, result);
            return new ValueTask<ProcessingResult>(result);
        }

        return CompleteAsync(pending, names, context, startTime);
    }

    private async ValueTask<ProcessingResult> CompleteAsync(
        ValueTask<ProcessingResult> pending,
        MetricNames names,
        ProcessingContext context,
        long startTime)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            RecordOutcome(names, context, startTime, result);
            return result;
        }
        catch (Exception)
        {
            var duration = _timeProvider.GetElapsedTime(startTime);
            _metricsCollector.IncrementCounter(names.Exceptions);
            _metricsCollector.RecordDuration(names.Duration, duration);
            throw;
        }
    }

    private void RecordOutcome(MetricNames names, ProcessingContext context, long startTime, ProcessingResult result)
    {
        var duration = _timeProvider.GetElapsedTime(startTime);

        if (result.Success)
        {
            _metricsCollector.IncrementCounter(names.Succeeded);
            _metricsCollector.RecordDuration(names.Duration, duration);
        }
        else
        {
            _metricsCollector.IncrementCounter(names.Failed);
            if (context.RetryCount > 0)
            {
                _metricsCollector.IncrementCounter(names.Retried, context.RetryCount);
            }
        }
    }

    private sealed class MetricNames(string messageTypeName)
    {
        public string Started { get; } = $"messages.{messageTypeName}.started";
        public string Succeeded { get; } = $"messages.{messageTypeName}.succeeded";
        public string Failed { get; } = $"messages.{messageTypeName}.failed";
        public string Retried { get; } = $"messages.{messageTypeName}.retried";
        public string Exceptions { get; } = $"messages.{messageTypeName}.exceptions";
        public string Duration { get; } = $"messages.{messageTypeName}.duration";
    }
}

/// <summary>
/// Represents the in memory metrics collector type.
/// </summary>
public class InMemoryMetricsCollector : IMetricsCollector
{
    private readonly ConcurrentDictionary<string, CounterSlot> _counters = new();
    private readonly ConcurrentDictionary<string, StatsSlot> _durations = new();
    private readonly ConcurrentDictionary<string, StatsSlot> _values = new();

    /// <summary>
    /// Executes increment counter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncrementCounter(string name, int value = 1)
    {
        var slot = _counters.TryGetValue(name, out var existing)
            ? existing
            : _counters.GetOrAdd(name, static _ => new CounterSlot());
        Interlocked.Add(ref slot.Value, value);
    }

    private sealed class CounterSlot
    {
        public long Value;
    }

    private sealed class StatsSlot
    {
#if NET9_0_OR_GREATER
        private readonly Lock _gate = new();
#else
        private readonly object _gate = new();
#endif
        private long _count;
        private double _total;
        private double _min;
        private double _max;

        public void Record(double value)
        {
            lock (_gate)
            {
                _count++;
                _total += value;
                if (_count == 1)
                {
                    _min = value;
                    _max = value;
                }
                else
                {
                    if (value < _min) _min = value;
                    if (value > _max) _max = value;
                }
            }
        }

        public bool TryRead(out long count, out double avg, out double min, out double max)
        {
            lock (_gate)
            {
                count = _count;
                if (count == 0)
                {
                    avg = 0;
                    min = 0;
                    max = 0;
                    return false;
                }

                avg = _total / count;
                min = _min;
                max = _max;
                return true;
            }
        }
    }

    /// <summary>
    /// Executes record duration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordDuration(string name, TimeSpan duration)
    {
        var slot = _durations.TryGetValue(name, out var existing)
            ? existing
            : _durations.GetOrAdd(name, static _ => new StatsSlot());
        slot.Record(duration.TotalMilliseconds);
    }

    /// <summary>
    /// Executes record value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordValue(string name, double value)
    {
        var slot = _values.TryGetValue(name, out var existing)
            ? existing
            : _values.GetOrAdd(name, static _ => new StatsSlot());
        slot.Record(value);
    }

    /// <summary>
    /// Executes get snapshot.
    /// </summary>
    public Dictionary<string, object> GetSnapshot()
    {
        var snapshot = new Dictionary<string, object>();

        foreach (var counter in _counters)
            snapshot[counter.Key] = Interlocked.Read(ref counter.Value.Value);

        foreach (var duration in _durations)
        {
            if (duration.Value.TryRead(out var count, out var avgMs, out var minMs, out var maxMs))
            {
                snapshot[$"{duration.Key}.count"] = count <= int.MaxValue ? (int)count : count;
                snapshot[$"{duration.Key}.avg_ms"] = avgMs;
                snapshot[$"{duration.Key}.max_ms"] = maxMs;
                snapshot[$"{duration.Key}.min_ms"] = minMs;
            }
        }

        return snapshot;
    }
}
