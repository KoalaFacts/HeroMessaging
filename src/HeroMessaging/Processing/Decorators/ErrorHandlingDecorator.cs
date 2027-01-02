using HeroMessaging.Utilities;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that adds error handling and retry logic to message processing
/// </summary>
public class ErrorHandlingDecorator(
    IMessageProcessor inner,
    IErrorHandler errorHandler,
    ILogger<ErrorHandlingDecorator> logger,
    TimeProvider timeProvider,
    int maxRetries = 3) : MessageProcessorDecorator(inner)
{
    private readonly IErrorHandler _errorHandler = errorHandler;
    private readonly ILogger<ErrorHandlingDecorator> _logger = logger;
    private readonly int _maxRetries = maxRetries;
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        ValueTask<ProcessingResult> firstAttempt;
        try
        {
            firstAttempt = _inner.ProcessAsync(message, context, cancellationToken);
        }
        catch (Exception ex)
        {
            return HandleFailureAndContinueAsync(message, context, ex, retryCount: 0, cancellationToken);
        }

        if (firstAttempt.IsCompletedSuccessfully)
        {
            var result = firstAttempt.Result;
            if (result.Success || result.Exception == null)
            {
                return new ValueTask<ProcessingResult>(result);
            }

            return HandleFailureAndContinueAsync(message, context, result.Exception, retryCount: 0, cancellationToken);
        }

        return CompleteFirstAttemptAsync(firstAttempt, message, context, cancellationToken);
    }

    private async ValueTask<ProcessingResult> CompleteFirstAttemptAsync(
        ValueTask<ProcessingResult> firstAttempt,
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken)
    {
        Exception? lastException;
        try
        {
            var result = await firstAttempt.ConfigureAwait(false);
            if (result.Success || result.Exception == null)
            {
                return result;
            }

            lastException = result.Exception;
        }
        catch (Exception ex)
        {
            lastException = ex;
        }

        return await HandleFailureAndContinueAsync(message, context, lastException, retryCount: 0, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ProcessingResult> HandleFailureAndContinueAsync(
        IMessage message,
        ProcessingContext context,
        Exception lastException,
        int retryCount,
        CancellationToken cancellationToken)
    {
        var currentException = lastException;

        while (true)
        {
            _logger.LogError(currentException,
                "Error processing message {MessageId} of type {MessageType}. Attempt {RetryCount}/{MaxRetries}",
                message.MessageId, message.GetType().Name, retryCount + 1, _maxRetries + 1);

            var errorContext = new ErrorContext
            {
                RetryCount = retryCount,
                MaxRetries = _maxRetries,
                Component = context.Component,
                FirstFailureTime = context.FirstFailureTime ?? _timeProvider.GetUtcNow(),
                LastFailureTime = _timeProvider.GetUtcNow(),
                Metadata = context.Metadata.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
            };

            var errorResult = await _errorHandler.HandleErrorAsync(message, currentException, errorContext, cancellationToken).ConfigureAwait(false);

            switch (errorResult.Action)
            {
                case ErrorAction.Retry:
                    retryCount++;
                    context = context.WithRetry(retryCount, context.FirstFailureTime);

                    if (errorResult.RetryDelay.HasValue)
                    {
                        _logger.LogDebug("Waiting {Delay}ms before retry", errorResult.RetryDelay.Value.TotalMilliseconds);
                        await CompatibilityHelpers.DelayAsync(errorResult.RetryDelay.Value, _timeProvider, cancellationToken).ConfigureAwait(false);
                    }
                    break;

                case ErrorAction.SendToDeadLetter:
                    _logger.LogWarning("Message {MessageId} sent to dead letter queue: {Reason}",
                        message.MessageId, errorResult.Reason);
                    return ProcessingResult.Failed(currentException, $"Sent to DLQ: {errorResult.Reason}");

                case ErrorAction.Discard:
                    _logger.LogWarning("Message {MessageId} discarded: {Reason}",
                        message.MessageId, errorResult.Reason);
                    return ProcessingResult.Failed(currentException, $"Discarded: {errorResult.Reason}");

                case ErrorAction.Escalate:
                    _logger.LogCritical(currentException, "Critical error processing message {MessageId}. Escalating.",
                        message.MessageId);
                    throw currentException;
                default:
                    retryCount++;
                    break;
            }

            if (retryCount > _maxRetries)
            {
                break;
            }

            try
            {
                var result = await _inner.ProcessAsync(message, context, cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    if (retryCount > 0)
                    {
                        _logger.LogInformation("Message {MessageId} succeeded after {RetryCount} retries",
                            message.MessageId, retryCount);
                    }
                    return result;
                }

                // If processing failed but no exception, treat as permanent failure
                if (result.Exception == null)
                {
                    return result;
                }

                currentException = result.Exception;
            }
            catch (Exception ex)
            {
                currentException = ex;
            }
        }

        // Max retries exceeded
        _logger.LogError("Message {MessageId} failed after {MaxRetries} retries", message.MessageId, _maxRetries);
        return ProcessingResult.Failed(currentException, $"Failed after {_maxRetries} retries");
    }
}
