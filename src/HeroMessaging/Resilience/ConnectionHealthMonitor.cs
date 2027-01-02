using HeroMessaging.Utilities;
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Resilience;

/// <summary>
/// Monitors connection health and provides metrics for resilience policies
/// </summary>
public class ConnectionHealthMonitor(
    ILogger<ConnectionHealthMonitor> logger,
    TimeProvider timeProvider,
    ConnectionHealthOptions? options = null) : BackgroundService
{
    private readonly ILogger<ConnectionHealthMonitor> _logger = logger;
    private readonly ConnectionHealthOptions _options = options ?? new ConnectionHealthOptions();
    private readonly ConcurrentDictionary<string, ConnectionHealthMetrics> _metrics = new();
#if NET9_0_OR_GREATER
    private readonly Lock _snapshotLock = new();
#else
    private readonly object _snapshotLock = new();
#endif
    private ConnectionHealthMetrics[] _metricsSnapshot = [];
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));


    /// <summary>
    /// Gets health metrics for a specific operation
    /// </summary>
    public ConnectionHealthMetrics GetMetrics(string operationName)
    {
        if (_metrics.TryGetValue(operationName, out var existing))
        {
            return existing;
        }

        lock (_snapshotLock)
        {
            if (_metrics.TryGetValue(operationName, out existing))
            {
                return existing;
            }

            var created = new ConnectionHealthMetrics(_timeProvider);
            _metrics[operationName] = created;
            var current = _metricsSnapshot;
            var updated = new ConnectionHealthMetrics[current.Length + 1];
            Array.Copy(current, updated, current.Length);
            updated[current.Length] = created;
            Volatile.Write(ref _metricsSnapshot, updated);
            return created;
        }
    }

    /// <summary>
    /// Records a successful operation
    /// </summary>
    public void RecordSuccess(string operationName, TimeSpan duration)
    {
        var metrics = GetMetrics(operationName);
        metrics.RecordSuccess(duration);
    }

    /// <summary>
    /// Records a failed operation
    /// </summary>
    public void RecordFailure(string operationName, Exception exception, TimeSpan duration)
    {
        var metrics = GetMetrics(operationName);
        metrics.RecordFailure(exception, duration);

        _logger.LogWarning(exception,
            "Connection failure for operation {OperationName} after {Duration}ms. Current failure rate: {FailureRate:P}",
            operationName, duration.TotalMilliseconds, metrics.FailureRate);
    }

    /// <summary>
    /// Gets overall health status
    /// </summary>
    public ConnectionHealthStatus GetOverallHealth()
    {
        var snapshot = Volatile.Read(ref _metricsSnapshot);
        if (snapshot.Length == 0)
            return ConnectionHealthStatus.Unknown;

        var unhealthyCount = 0;
        var threshold = _options.UnhealthyFailureRate;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i].IsUnhealthy(threshold))
            {
                unhealthyCount++;
            }
        }

        if (unhealthyCount == 0)
            return ConnectionHealthStatus.Healthy;

        var unhealthyRatio = (double)unhealthyCount / snapshot.Length;

        return unhealthyRatio > 0.5
            ? ConnectionHealthStatus.Unhealthy
            : ConnectionHealthStatus.Degraded;
    }

    /// <summary>
    /// Gets health report with detailed metrics
    /// </summary>
    public ConnectionHealthReport GetHealthReport()
    {
        return new ConnectionHealthReport
        {
            OverallStatus = GetOverallHealth(),
            Timestamp = _timeProvider.GetUtcNow(),
            OperationMetrics = _metrics.ToDictionary(
                kvp => kvp.Key,
                kvp => new OperationHealthData
                {
                    TotalRequests = kvp.Value.TotalRequests,
                    SuccessfulRequests = kvp.Value.SuccessfulRequests,
                    FailedRequests = kvp.Value.FailedRequests,
                    FailureRate = kvp.Value.FailureRate,
                    AverageResponseTime = kvp.Value.AverageResponseTime,
                    LastFailureTime = kvp.Value.LastFailureTime,
                    LastFailureReason = kvp.Value.LastFailureReason,
                    CircuitBreakerState = kvp.Value.IsCircuitBreakerOpen ? "Open" : "Closed"
                })
        };
    }
    /// <summary>
    /// Executes execute async.
    /// </summary>

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Periodic health check logging
                var report = GetHealthReport();

                if (report.OverallStatus == ConnectionHealthStatus.Unhealthy)
                {
                    _logger.LogError("Connection health is UNHEALTHY. {UnhealthyOperations} operations are failing.",
                        report.OperationMetrics.Count(o => o.Value.FailureRate > _options.UnhealthyFailureRate));
                }
                else if (report.OverallStatus == ConnectionHealthStatus.Degraded)
                {
                    _logger.LogWarning("Connection health is DEGRADED. Some operations experiencing failures.");
                }

                // Cleanup old metrics
                CleanupOldMetrics();

                await CompatibilityHelpers.DelayAsync(_options.HealthCheckInterval, _timeProvider, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error during connection health monitoring");
                await CompatibilityHelpers.DelayAsync(TimeSpan.FromMinutes(1), _timeProvider, stoppingToken);
            }
        }
    }

    private void CleanupOldMetrics()
    {
        var snapshot = Volatile.Read(ref _metricsSnapshot);
        if (snapshot.Length == 0)
            return;

        var cutoff = _timeProvider.GetUtcNow() - _options.MetricsRetention;

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].CleanupOldData(cutoff);
        }
    }
}

/// <summary>
/// Tracks connection health metrics for a specific operation
/// </summary>
public class ConnectionHealthMetrics
{
    internal const int MaxRecentSamples = 4096;

    private readonly Sample[] _samples = new Sample[MaxRecentSamples];
#if NET9_0_OR_GREATER
    private readonly Lock _samplesLock = new();
#else
    private readonly object _samplesLock = new();
#endif
    private int _head;
    private int _count;
    private long _durationTicksSum;
    private readonly TimeProvider _timeProvider;
    private long _totalRequests;
    /// <summary>
    /// Represents successful requests.
    /// </summary>
    private long _successfulRequests;
    private long _failedRequests;
    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionHealthMetrics"/> class.
    /// </summary>

    public ConnectionHealthMetrics(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }
    /// <summary>
    /// Gets total requests.
    /// </summary>

    public long TotalRequests => Interlocked.Read(ref _totalRequests);
    /// <summary>
    /// Gets successful requests.
    /// </summary>
    public long SuccessfulRequests => Interlocked.Read(ref _successfulRequests);
    /// <summary>
    /// Gets failed requests.
    /// </summary>
    public long FailedRequests => Interlocked.Read(ref _failedRequests);
    /// <summary>
    /// Gets failure rate.
    /// </summary>
    public double FailureRate
    {
        get
        {
            var total = TotalRequests;
            return total == 0 ? 0 : (double)FailedRequests / total;
        }
    }
    /// <summary>
    /// Gets or sets last failure time.
    /// </summary>
    public DateTimeOffset LastFailureTime { get; private set; }
    /// <summary>
    /// Gets or sets last failure reason.
    /// </summary>
    public string LastFailureReason { get; private set; } = string.Empty;
    /// <summary>
    /// Gets or sets is circuit breaker open.
    /// </summary>
    public bool IsCircuitBreakerOpen { get; private set; }
    /// <summary>
    /// Gets average response time.
    /// </summary>

    public TimeSpan AverageResponseTime
    {
        get
        {
            lock (_samplesLock)
            {
                return _count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(_durationTicksSum / _count);
            }
        }
    }

    internal int RecentSampleCount
    {
        get
        {
            lock (_samplesLock)
            {
                return _count;
            }
        }
    }

    /// <summary>
    /// Executes record success.
    /// </summary>

    public void RecordSuccess(TimeSpan duration)
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Increment(ref _successfulRequests);
        AddSample(_timeProvider.GetUtcNow().UtcTicks, duration.Ticks);
        IsCircuitBreakerOpen = false;
    }
    /// <summary>
    /// Executes record failure.
    /// </summary>

    public void RecordFailure(Exception exception, TimeSpan duration)
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Increment(ref _failedRequests);

        var now = _timeProvider.GetUtcNow();
        LastFailureTime = now;
        LastFailureReason = exception.Message;
        AddSample(now.UtcTicks, duration.Ticks);
    }

    private void AddSample(long timestampUtcTicks, long durationTicks)
    {
        lock (_samplesLock)
        {
            if (_count == MaxRecentSamples)
            {
                _durationTicksSum -= _samples[_head].DurationTicks;
                _samples[_head] = new Sample(timestampUtcTicks, durationTicks);
                _head = (_head + 1) % MaxRecentSamples;
            }
            else
            {
                var tail = (_head + _count) % MaxRecentSamples;
                _samples[tail] = new Sample(timestampUtcTicks, durationTicks);
                _count++;
            }

            _durationTicksSum += durationTicks;
        }
    }

    /// <summary>
    /// Executes set circuit breaker state.
    /// </summary>

    public void SetCircuitBreakerState(bool isOpen)
    {
        IsCircuitBreakerOpen = isOpen;
    }
    /// <summary>
    /// Executes is unhealthy.
    /// </summary>

    public bool IsUnhealthy(double failureThreshold)
    {
        return FailureRate > failureThreshold || IsCircuitBreakerOpen;
    }
    /// <summary>
    /// Executes cleanup old data.
    /// </summary>

    public void CleanupOldData(DateTimeOffset cutoff)
    {
        var cutoffTicks = cutoff.UtcTicks;
        lock (_samplesLock)
        {
            while (_count > 0 && _samples[_head].TimestampUtcTicks < cutoffTicks)
            {
                _durationTicksSum -= _samples[_head].DurationTicks;
                _head = (_head + 1) % MaxRecentSamples;
                _count--;
            }

            if (_count == 0)
            {
                _head = 0;
                _durationTicksSum = 0;
            }
        }
    }

    private readonly record struct Sample(long TimestampUtcTicks, long DurationTicks);
}

/// <summary>
/// Configuration options for connection health monitoring
/// </summary>
public class ConnectionHealthOptions
{
    /// <summary>
    /// Gets or sets health check interval.
    /// </summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>
    /// Gets or sets metrics retention.
    /// </summary>
    public TimeSpan MetricsRetention { get; set; } = TimeSpan.FromHours(1);
    /// <summary>
    /// Gets or sets unhealthy failure rate.
    /// </summary>
    public double UnhealthyFailureRate { get; set; } = 0.5;
}

/// <summary>
/// Health status enumeration
/// </summary>
public enum ConnectionHealthStatus
{
    /// <summary>
    /// Specifies unknown.
    /// </summary>
    Unknown,
    /// <summary>
    /// Specifies healthy.
    /// </summary>
    Healthy,
    /// <summary>
    /// Specifies degraded.
    /// </summary>
    Degraded,
    /// <summary>
    /// Specifies unhealthy.
    /// </summary>
    Unhealthy
}

/// <summary>
/// Comprehensive health report
/// </summary>
public class ConnectionHealthReport
{
    /// <summary>
    /// Gets or sets overall status.
    /// </summary>
    public ConnectionHealthStatus OverallStatus { get; set; }
    /// <summary>
    /// Gets or sets timestamp.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }
    /// <summary>
    /// Gets or sets operation metrics.
    /// </summary>
    public Dictionary<string, OperationHealthData> OperationMetrics { get; set; } = [];
}

/// <summary>
/// Health data for a specific operation
/// </summary>
public class OperationHealthData
{
    /// <summary>
    /// Gets or sets total requests.
    /// </summary>
    public long TotalRequests { get; set; }
    /// <summary>
    /// Gets or sets successful requests.
    /// </summary>
    public long SuccessfulRequests { get; set; }
    /// <summary>
    /// Gets or sets failed requests.
    /// </summary>
    public long FailedRequests { get; set; }
    /// <summary>
    /// Gets or sets failure rate.
    /// </summary>
    public double FailureRate { get; set; }
    /// <summary>
    /// Gets or sets average response time.
    /// </summary>
    public TimeSpan AverageResponseTime { get; set; }
    /// <summary>
    /// Gets or sets last failure time.
    /// </summary>
    public DateTimeOffset LastFailureTime { get; set; }
    /// <summary>
    /// Gets or sets last failure reason.
    /// </summary>
    public string LastFailureReason { get; set; } = string.Empty;
    /// <summary>
    /// Gets or sets circuit breaker state.
    /// </summary>
    public string CircuitBreakerState { get; set; } = "Closed";
}
