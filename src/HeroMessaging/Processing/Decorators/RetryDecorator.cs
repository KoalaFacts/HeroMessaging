using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Policies;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Logging;

// Uses centralized RetryDelayCalculator and ErrorClassifier utilities

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that adds retry logic to message processing
/// </summary>
public class RetryDecorator(
    IMessageProcessor inner,
    ILogger<RetryDecorator> logger,
    TimeProvider timeProvider,
    IRetryPolicy? retryPolicy = null) : MessageProcessorDecorator(inner)
{
    private readonly ILogger<RetryDecorator> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly IRetryPolicy _retryPolicy = retryPolicy ?? ExponentialBackoffRetryPolicy.Default;
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        var maxRetries = _retryPolicy.MaxRetries;
        try
        {
            var firstAttempt = _inner.ProcessAsync(message, context, cancellationToken);
            if (firstAttempt.IsCompletedSuccessfully)
            {
                var result = firstAttempt.Result;
                if (result.Success || !_retryPolicy.ShouldRetry(result.Exception, 0))
                {
                    return new ValueTask<ProcessingResult>(result);
                }

                return ProcessAsyncSlow(message, context, maxRetries, result.Exception, startRetryCount: 0, cancellationToken);
            }

            return AwaitFirstAttemptAsync(message, context, maxRetries, firstAttempt, cancellationToken);
        }
        catch (Exception ex) when (_retryPolicy.ShouldRetry(ex, 0))
        {
            return ProcessAsyncSlow(message, context, maxRetries, ex, startRetryCount: 0, cancellationToken);
        }
    }

    private async ValueTask<ProcessingResult> AwaitFirstAttemptAsync(
        IMessage message,
        ProcessingContext context,
        int maxRetries,
        ValueTask<ProcessingResult> firstAttempt,
        CancellationToken cancellationToken)
    {
        Exception? lastException;
        try
        {
            var result = await firstAttempt.ConfigureAwait(false);
            if (result.Success || !_retryPolicy.ShouldRetry(result.Exception, 0))
            {
                return result;
            }

            lastException = result.Exception;
        }
        catch (Exception ex) when (_retryPolicy.ShouldRetry(ex, 0))
        {
            lastException = ex;
        }

        return await ProcessAsyncSlow(message, context, maxRetries, lastException, startRetryCount: 0, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<ProcessingResult> ProcessAsyncSlow(
        IMessage message,
        ProcessingContext context,
        int maxRetries,
        Exception? lastException,
        int startRetryCount,
        CancellationToken cancellationToken)
    {
        var retryCount = startRetryCount;
        if (retryCount < maxRetries)
        {
            var delay = _retryPolicy.GetRetryDelay(retryCount);
            _logger.LogWarning("Retry {RetryCount}/{MaxRetries} for message {MessageId} after {DelayMs}ms",
                retryCount + 1, maxRetries, message.MessageId, delay.TotalMilliseconds);

            context = context.WithRetry(retryCount + 1, context.FirstFailureTime);

            await CompatibilityHelpers.DelayAsync(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        retryCount++;

        while (retryCount <= maxRetries)
        {
            try
            {
                var result = await _inner.ProcessAsync(message, context, cancellationToken).ConfigureAwait(false);

                if (result.Success || !_retryPolicy.ShouldRetry(result.Exception, retryCount))
                {
                    if (retryCount > 0 && result.Success)
                    {
                        _logger.LogInformation("Message {MessageId} succeeded after {RetryCount} retries",
                            message.MessageId, retryCount);
                    }
                    return result;
                }

                lastException = result.Exception;
            }
            catch (Exception ex) when (_retryPolicy.ShouldRetry(ex, retryCount))
            {
                lastException = ex;
            }

            if (retryCount < maxRetries)
            {
                var delay = _retryPolicy.GetRetryDelay(retryCount);
                _logger.LogWarning("Retry {RetryCount}/{MaxRetries} for message {MessageId} after {DelayMs}ms",
                    retryCount + 1, maxRetries, message.MessageId, delay.TotalMilliseconds);

                context = context.WithRetry(retryCount + 1, context.FirstFailureTime);

                await CompatibilityHelpers.DelayAsync(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            retryCount++;
        }

        _logger.LogError("Message {MessageId} failed after {MaxRetries} retries", message.MessageId, maxRetries);
        return ProcessingResult.Failed(
            lastException ?? new Exception("Processing failed after retries"),
            $"Failed after {maxRetries} retries");
    }
}

/// <summary>
/// Exponential backoff retry policy with jitter.
/// Uses centralized RetryDelayCalculator and ErrorClassifier utilities.
/// </summary>
public class ExponentialBackoffRetryPolicy(
    int maxRetries = 3,
    TimeSpan? baseDelay = null,
    TimeSpan? maxDelay = null,
    double jitterFactor = RetryDelayCalculator.DefaultJitterFactor) : IRetryPolicy
{
    internal static readonly ExponentialBackoffRetryPolicy Default = new();

    /// <summary>
    /// Gets max retries.
    /// </summary>
    public int MaxRetries { get; } = maxRetries;
    private readonly TimeSpan _baseDelay = baseDelay ?? RetryDelayCalculator.DefaultBaseDelay;
    /// <summary>
    /// Represents max delay.
    /// </summary>
    private readonly TimeSpan _maxDelay = maxDelay ?? RetryDelayCalculator.DefaultMaxDelay;
    private readonly double _jitterFactor = jitterFactor;
    /// <summary>
    /// Executes should retry.
    /// </summary>

    public bool ShouldRetry(Exception? exception, int attemptNumber)
    {
        return ErrorClassifier.ShouldRetry(exception, attemptNumber, MaxRetries);
    }
    /// <summary>
    /// Executes get retry delay.
    /// </summary>

    public TimeSpan GetRetryDelay(int attemptNumber)
    {
        return RetryDelayCalculator.Calculate(attemptNumber, _baseDelay, _maxDelay, _jitterFactor);
    }
}
