using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Choreography;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that sets up correlation context for message processing
/// Enables choreography pattern by propagating correlation and causation IDs through async operations
/// </summary>
public class CorrelationContextDecorator(
    IMessageProcessor inner,
    ILogger<CorrelationContextDecorator> logger) : MessageProcessorDecorator(inner)
{
    private readonly ILogger<CorrelationContextDecorator> _logger = logger;
    private readonly bool _isNullLogger = ReferenceEquals(logger, Microsoft.Extensions.Logging.Abstractions.NullLogger<CorrelationContextDecorator>.Instance);
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        var correlationScope = CorrelationContext.BeginMessageScope(message);
        ValueTask<ProcessingResult> pending;
        try
        {
            if (!_isNullLogger && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(
                    "Processing message {MessageId} with CorrelationId={CorrelationId}, CausationId={CausationId}",
                    message.MessageId,
                    message.CorrelationId,
                    message.CausationId);

            // Attach correlation metadata lazily so hot paths avoid materializing ImmutableDictionary.
            var enrichedContext = context.WithCorrelation(
                message.MessageId,
                message.CorrelationId,
                message.CausationId);

            pending = _inner.ProcessAsync(message, enrichedContext, cancellationToken);
        }
        finally
        {
            // Restore the caller's ExecutionContext immediately; async inner invocations already captured
            // the new correlation state in their own copy-on-write ExecutionContext before returning pending.
            correlationScope.Dispose();
        }

        if (_isNullLogger)
        {
            return pending;
        }

        if (pending.IsCompletedSuccessfully)
        {
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace(
                    "Completed processing message {MessageId} in correlation {CorrelationId}",
                    message.MessageId,
                    message.CorrelationId);
            }

            return pending;
        }

        return _logger.IsEnabled(LogLevel.Trace)
            ? CompleteWithTraceAsync(pending, message)
            : pending;
    }

    private async ValueTask<ProcessingResult> CompleteWithTraceAsync(
        ValueTask<ProcessingResult> pending,
        IMessage message)
    {
        var result = await pending.ConfigureAwait(false);

        if (!_isNullLogger && _logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace(
                "Completed processing message {MessageId} in correlation {CorrelationId}",
                message.MessageId,
                message.CorrelationId);
        }

        return result;
    }
}
