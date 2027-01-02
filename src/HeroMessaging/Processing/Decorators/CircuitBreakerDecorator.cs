using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that implements circuit breaker pattern to prevent cascading failures
/// </summary>
public class CircuitBreakerDecorator : MessageProcessorDecorator
{
    private readonly ILogger<CircuitBreakerDecorator> _logger;
    private readonly CircuitBreakerOptions _options;
    private readonly CircuitBreakerState _state;
    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerDecorator"/> class.
    /// </summary>

    public CircuitBreakerDecorator(
        IMessageProcessor inner,
        ILogger<CircuitBreakerDecorator> logger,
        TimeProvider timeProvider,
        CircuitBreakerOptions? options = null) : base(inner)
    {
        _logger = logger;
        _options = options ?? new CircuitBreakerOptions();
        _state = new CircuitBreakerState(_options, timeProvider ?? throw new ArgumentNullException(nameof(timeProvider)));
    }
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        if (!_state.CanProcess())
        {
            _logger.LogWarning(
                "Circuit breaker is {State}. Rejecting message {MessageId}",
                _state.CurrentState,
                message.MessageId);

            return new ValueTask<ProcessingResult>(ProcessingResult.Failed(
                new CircuitBreakerOpenException($"Circuit breaker is {_state.CurrentState}"),
                $"Circuit breaker is {_state.CurrentState}"));
        }

        ValueTask<ProcessingResult> pending;
        try
        {
            pending = _inner.ProcessAsync(message, context, cancellationToken);
        }
        catch (Exception ex)
        {
            RecordException(ex);
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            RecordOutcome(result);
            return new ValueTask<ProcessingResult>(result);
        }

        return CompleteAsync(pending);
    }

    private async ValueTask<ProcessingResult> CompleteAsync(ValueTask<ProcessingResult> pending)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            RecordOutcome(result);
            return result;
        }
        catch (Exception ex)
        {
            RecordException(ex);
            throw;
        }
    }

    private void RecordOutcome(ProcessingResult result)
    {
        if (result.Success)
        {
            _state.RecordSuccess();

            if (_state.StateChanged)
            {
                _logger.LogInformation(
                    "Circuit breaker state changed to {State} after success",
                    _state.CurrentState);
            }
        }
        else
        {
            _state.RecordFailure();

            if (_state.StateChanged)
            {
                _logger.LogWarning(
                    "Circuit breaker state changed to {State} after failure. Failure rate: {Rate:P}",
                    _state.CurrentState,
                    _state.FailureRate);
            }
        }
    }

    private void RecordException(Exception ex)
    {
        _state.RecordFailure();

        if (_state.StateChanged)
        {
            _logger.LogError(ex,
                "Circuit breaker state changed to {State} after exception. Failure rate: {Rate:P}",
                _state.CurrentState,
                _state.FailureRate);
        }
    }
}

/// <summary>
/// Circuit breaker configuration options
/// </summary>
public class CircuitBreakerOptions
{
    /// <summary>
    /// Number of failures before opening the circuit
    /// </summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>
    /// Time window for counting failures
    /// </summary>
    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Minimum throughput required before calculating failure rate
    /// </summary>
    public int MinimumThroughput { get; set; } = 10;

    /// <summary>
    /// Duration to wait before attempting to half-open the circuit
    /// </summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Failure rate threshold (0.0 to 1.0)
    /// </summary>
    public double FailureRateThreshold { get; set; } = 0.5;

    /// <summary>
    /// Number of consecutive successes required in half-open state to close the circuit
    /// </summary>
    public int HalfOpenSuccessesRequired { get; set; } = 3;
}

/// <summary>
/// Manages circuit breaker state transitions
/// </summary>
internal class CircuitBreakerState(CircuitBreakerOptions options, TimeProvider timeProvider)
{
    private const int BucketCount = 64;

    private readonly CircuitBreakerOptions _options = options;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly long _bucketTicks = Math.Max(1L, (options.SamplingDuration.Ticks + BucketCount - 1) / BucketCount);
    private readonly WindowBucket[] _buckets = CreateEmptyBuckets();
    private DateTimeOffset _lastStateChange = timeProvider.GetUtcNow();
    private int _halfOpenSuccesses;
#if NET9_0_OR_GREATER
    private readonly Lock _stateLock = new();
#else
    private readonly object _stateLock = new();
#endif

    public CircuitState CurrentState { get; private set; } = CircuitState.Closed;
    public bool StateChanged { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanProcess()
    {
        lock (_stateLock)
        {
            StateChanged = false;

            switch (CurrentState)
            {
                case CircuitState.Closed:
                    return true;

                case CircuitState.Open:
                    if (_timeProvider.GetUtcNow() - _lastStateChange >= _options.BreakDuration)
                    {
                        TransitionTo(CircuitState.HalfOpen);
                        return true;
                    }
                    return false;

                case CircuitState.HalfOpen:
                    return true;

                default:
                    return false;
            }
        }
    }

    public void RecordSuccess()
    {
        lock (_stateLock)
        {
            var now = _timeProvider.GetUtcNow();
            RecordBucket(now, success: true);
            StateChanged = false;

            if (CurrentState == CircuitState.HalfOpen)
            {
                _halfOpenSuccesses++;
                if (_halfOpenSuccesses >= _options.HalfOpenSuccessesRequired)
                {
                    TransitionTo(CircuitState.Closed);
                }
            }
        }
    }

    public void RecordFailure()
    {
        lock (_stateLock)
        {
            var now = _timeProvider.GetUtcNow();
            RecordBucket(now, success: false);
            StateChanged = false;

            switch (CurrentState)
            {
                case CircuitState.Closed:
                    if (ShouldOpen(now))
                    {
                        TransitionTo(CircuitState.Open);
                    }
                    break;

                case CircuitState.HalfOpen:
                    TransitionTo(CircuitState.Open);
                    break;
                case CircuitState.Open:
                    break;
                default:
                    break;
            }
        }
    }

    public double FailureRate
    {
        get
        {
            var now = _timeProvider.GetUtcNow();
            lock (_stateLock)
            {
                var (total, failures) = GetWindowTotals(now);
                return total == 0 ? 0 : (double)failures / total;
            }
        }
    }

    private void TransitionTo(CircuitState newState)
    {
        if (CurrentState != newState)
        {
            CurrentState = newState;
            _lastStateChange = _timeProvider.GetUtcNow();
            StateChanged = true;

            if (newState == CircuitState.HalfOpen)
            {
                _halfOpenSuccesses = 0;
            }
        }
    }

    private bool ShouldOpen(DateTimeOffset now)
    {
        var (total, failures) = GetWindowTotals(now);

        if (total < _options.MinimumThroughput)
            return false;

        var failureRate = (double)failures / total;

        return failures >= _options.FailureThreshold ||
               failureRate >= _options.FailureRateThreshold;
    }

    private void RecordBucket(DateTimeOffset now, bool success)
    {
        var nowTicks = now.UtcTicks;
        var bucketIndex = nowTicks / _bucketTicks;
        var slot = (int)((ulong)bucketIndex % BucketCount);
        ref var bucket = ref _buckets[slot];

        if (bucket.BucketIndex != bucketIndex)
        {
            bucket.BucketIndex = bucketIndex;
            bucket.Successes = 0;
            bucket.Failures = 0;
        }

        bucket.LastTicks = nowTicks;
        if (success)
        {
            bucket.Successes++;
        }
        else
        {
            bucket.Failures++;
        }
    }

    private (int Total, int Failures) GetWindowTotals(DateTimeOffset now)
    {
        var cutoffTicks = (now - _options.SamplingDuration).UtcTicks;
        var successes = 0;
        var failures = 0;

        for (var i = 0; i < BucketCount; i++)
        {
            ref readonly var bucket = ref _buckets[i];
            if (bucket.BucketIndex != long.MinValue && bucket.LastTicks >= cutoffTicks)
            {
                successes += bucket.Successes;
                failures += bucket.Failures;
            }
        }

        return (successes + failures, failures);
    }

    private static WindowBucket[] CreateEmptyBuckets()
    {
        var buckets = new WindowBucket[BucketCount];
        for (var i = 0; i < buckets.Length; i++)
        {
            buckets[i].BucketIndex = long.MinValue;
        }

        return buckets;
    }

    private struct WindowBucket
    {
        public long BucketIndex;
        public long LastTicks;
        public int Successes;
        public int Failures;
    }
}

/// <summary>
/// Circuit breaker states
/// </summary>
public enum CircuitState
{
    /// <summary>
    /// Circuit is closed, requests flow normally
    /// </summary>
    Closed,

    /// <summary>
    /// Circuit is open, requests are rejected
    /// </summary>
    Open,

    /// <summary>
    /// Circuit is half-open, limited requests allowed to test recovery
    /// </summary>
    HalfOpen
}

/// <summary>
/// Exception thrown when circuit breaker is open
/// </summary>
public class CircuitBreakerOpenException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class.
    /// </summary>
    public CircuitBreakerOpenException() : base("Circuit breaker is open") { }
    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class.
    /// </summary>
    public CircuitBreakerOpenException(string message) : base(message) { }
    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerOpenException"/> class.
    /// </summary>
    public CircuitBreakerOpenException(string message, Exception innerException) : base(message, innerException) { }
}
