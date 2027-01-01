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
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        var messageId = message.MessageId.ToString();
        var correlationId = string.IsNullOrEmpty(message.CorrelationId) ? messageId : message.CorrelationId;
        var correlationScope = CorrelationContext.BeginStructScope(correlationId, messageId);
        ValueTask<ProcessingResult> pending;
        try
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(
                    "Processing message {MessageId} with CorrelationId={CorrelationId}, CausationId={CausationId}",
                    message.MessageId,
                    message.CorrelationId,
                    message.CausationId);

            // Add correlation information to processing context metadata using builder to avoid intermediate trees.
            var metadataBuilder = context.Metadata.ToBuilder();
            metadataBuilder["CorrelationId"] = message.CorrelationId ?? messageId;
            metadataBuilder["CausationId"] = message.CausationId ?? string.Empty;
            metadataBuilder["MessageId"] = messageId;

            var enrichedContext = context with
            {
                Metadata = metadataBuilder.ToImmutable()
            };

            pending = _inner.ProcessAsync(message, enrichedContext, cancellationToken);
        }
        finally
        {
            // Restore the caller's ExecutionContext immediately; async inner invocations already captured
            // the new correlation state in their own copy-on-write ExecutionContext before returning pending.
            correlationScope.Dispose();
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

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace(
                "Completed processing message {MessageId} in correlation {CorrelationId}",
                message.MessageId,
                message.CorrelationId);
        }

        return result;
    }
}
