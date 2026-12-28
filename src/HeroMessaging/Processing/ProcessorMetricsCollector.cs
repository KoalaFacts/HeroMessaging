using HeroMessaging.Abstractions.Processing;

namespace HeroMessaging.Processing;

/// <summary>
/// Thread-safe metrics collector for message processors.
/// Centralizes duration tracking, success/failure counting, and metrics calculation.
/// </summary>
internal sealed class ProcessorMetricsCollector
{
    private readonly TimeProvider _timeProvider;
    private readonly int _metricsHistorySize;
    private readonly long[] _durations;
    private int _durationIndex;
    private int _durationCount;
    private long _processedCount;
    private long _failedCount;

#if NET9_0_OR_GREATER
    private readonly Lock _lock = new();
#else
    private readonly object _lock = new();
#endif

    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessorMetricsCollector"/> class.
    /// </summary>
    /// <param name="timeProvider">The time provider for timing measurements.</param>
    /// <param name="metricsHistorySize">Maximum number of duration samples to keep. Defaults to 100.</param>
    public ProcessorMetricsCollector(TimeProvider timeProvider, int metricsHistorySize = ProcessingConstants.DefaultMetricsHistorySize)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (metricsHistorySize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(metricsHistorySize));
        }

        _metricsHistorySize = metricsHistorySize;
        _durations = metricsHistorySize > 0 ? new long[metricsHistorySize] : [];
    }

    /// <summary>
    /// Records a successful operation with its duration.
    /// </summary>
    /// <param name="elapsedMilliseconds">The duration of the operation in milliseconds.</param>
    public void RecordSuccess(long elapsedMilliseconds)
    {
        lock (_lock)
        {
            _processedCount++;
            if (_metricsHistorySize > 0)
            {
                _durations[_durationIndex] = elapsedMilliseconds;
                _durationIndex = (_durationIndex + 1) % _metricsHistorySize;
                if (_durationCount < _metricsHistorySize)
                {
                    _durationCount++;
                }
            }
        }
    }

    /// <summary>
    /// Records a failed operation.
    /// </summary>
    public void RecordFailure()
    {
        lock (_lock)
        {
            _failedCount++;
        }
    }

    /// <summary>
    /// Executes an action and records its metrics.
    /// </summary>
    /// <param name="action">The action to execute.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task ExecuteWithMetricsAsync(Func<Task> action)
    {
        var startTime = _timeProvider.GetTimestamp();
        try
        {
            await action().ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            RecordSuccess((long)elapsedMs);
        }
        catch
        {
            RecordFailure();
            throw;
        }
    }

    /// <summary>
    /// Executes a function and records its metrics.
    /// </summary>
    /// <typeparam name="T">The return type.</typeparam>
    /// <param name="func">The function to execute.</param>
    /// <returns>The result of the function.</returns>
    public async Task<T> ExecuteWithMetricsAsync<T>(Func<Task<T>> func)
    {
        var startTime = _timeProvider.GetTimestamp();
        try
        {
            var result = await func().ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            RecordSuccess((long)elapsedMs);
            return result;
        }
        catch
        {
            RecordFailure();
            throw;
        }
    }

    private double CalculateAverageDuration()
    {
        if (_durationCount == 0)
        {
            return 0;
        }

        long sum = 0;
        for (var i = 0; i < _durationCount; i++)
        {
            sum += _durations[i];
        }

        return (double)sum / _durationCount;
    }

    /// <summary>
    /// Gets the current metrics snapshot.
    /// </summary>
    /// <returns>A snapshot of the current metrics.</returns>
    public IProcessorMetrics GetMetrics()
    {
        lock (_lock)
        {
            return new ProcessorMetrics
            {
                ProcessedCount = _processedCount,
                FailedCount = _failedCount,
                AverageDuration = _durationCount > 0
                    ? TimeSpan.FromMilliseconds(CalculateAverageDuration())
                    : TimeSpan.Zero
            };
        }
    }

    /// <summary>
    /// Gets query processor specific metrics.
    /// </summary>
    /// <returns>A snapshot of the current metrics for query processors.</returns>
    public IQueryProcessorMetrics GetQueryMetrics()
    {
        lock (_lock)
        {
            return new QueryProcessorMetrics
            {
                ProcessedCount = _processedCount,
                FailedCount = _failedCount,
                AverageDuration = _durationCount > 0
                    ? TimeSpan.FromMilliseconds(CalculateAverageDuration())
                    : TimeSpan.Zero,
                CacheHitRate = 0 // TODO: Add cache tracking if needed
            };
        }
    }
}

/// <summary>
/// Standard processor metrics implementation.
/// </summary>
public class ProcessorMetrics : IProcessorMetrics
{
    /// <summary>
    /// Gets processed count.
    /// </summary>
    public long ProcessedCount { get; init; }
    /// <summary>
    /// Gets failed count.
    /// </summary>
    public long FailedCount { get; init; }
    /// <summary>
    /// Gets average duration.
    /// </summary>
    public TimeSpan AverageDuration { get; init; }
}

/// <summary>
/// Query processor metrics implementation with cache hit rate tracking.
/// </summary>
public class QueryProcessorMetrics : IQueryProcessorMetrics
{
    /// <summary>
    /// Gets processed count.
    /// </summary>
    public long ProcessedCount { get; init; }
    /// <summary>
    /// Gets failed count.
    /// </summary>
    public long FailedCount { get; init; }
    /// <summary>
    /// Gets average duration.
    /// </summary>
    public TimeSpan AverageDuration { get; init; }
    /// <summary>
    /// Gets cache hit rate.
    /// </summary>
    public double CacheHitRate { get; init; }
}
