using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that adds logging to message processing
/// </summary>
public class LoggingDecorator(
    IMessageProcessor inner,
    ILogger<LoggingDecorator> logger,
    TimeProvider timeProvider,
    LogLevel successLogLevel = LogLevel.Debug,
    bool logPayload = false) : MessageProcessorDecorator(inner)
{
    private readonly ILogger<LoggingDecorator> _logger = logger;
    private readonly bool _isNullLogger = ReferenceEquals(logger, Microsoft.Extensions.Logging.Abstractions.NullLogger<LoggingDecorator>.Instance);
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly LogLevel _successLogLevel = successLogLevel;
    private readonly bool _logPayload = logPayload;
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        if (_isNullLogger)
        {
            return _inner.ProcessAsync(message, context, cancellationToken);
        }

        var debugEnabled = _logger.IsEnabled(LogLevel.Debug);
        var tracePayload = _logPayload && _logger.IsEnabled(LogLevel.Trace);
        var successEnabled = _logger.IsEnabled(_successLogLevel);
        var warningEnabled = _logger.IsEnabled(LogLevel.Warning);
        var errorEnabled = _logger.IsEnabled(LogLevel.Error);

        if (!debugEnabled && !tracePayload && !successEnabled && !warningEnabled && !errorEnabled)
        {
            return _inner.ProcessAsync(message, context, cancellationToken);
        }

        var startTime = _timeProvider.GetTimestamp();
        string? messageType = null;

        if (debugEnabled)
        {
            messageType = message.GetType().Name;
            _logger.LogDebug("Processing {MessageType} with ID {MessageId} in component {Component}",
                messageType, message.MessageId, context.Component);
        }

        if (tracePayload)
        {
            _logger.LogTrace("Message payload: {@Message}", message);
        }

        ValueTask<ProcessingResult> pending;
        try
        {
            pending = _inner.ProcessAsync(message, context, cancellationToken);
        }
        catch (Exception ex)
        {
            if (errorEnabled)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _logger.LogError(ex,
                    "Exception processing {MessageType} with ID {MessageId} after {ElapsedMs}ms",
                    messageType ?? message.GetType().Name, message.MessageId, elapsedMs);
            }
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            if (result.Success && !successEnabled)
            {
                return new ValueTask<ProcessingResult>(result);
            }

            LogOutcome(result, message, messageType, startTime);
            return new ValueTask<ProcessingResult>(result);
        }

        return CompleteAsync(pending, message, messageType, startTime, errorEnabled);
    }

    private async ValueTask<ProcessingResult> CompleteAsync(
        ValueTask<ProcessingResult> pending,
        IMessage message,
        string? messageType,
        long startTime,
        bool errorEnabled)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            LogOutcome(result, message, messageType, startTime);
            return result;
        }
        catch (Exception ex)
        {
            if (errorEnabled)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _logger.LogError(ex,
                    "Exception processing {MessageType} with ID {MessageId} after {ElapsedMs}ms",
                    messageType ?? message.GetType().Name, message.MessageId, elapsedMs);
            }
            throw;
        }
    }

    private void LogOutcome(ProcessingResult result, IMessage message, string? messageType, long startTime)
    {
        if (result.Success)
        {
            if (_logger.IsEnabled(_successLogLevel))
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _logger.Log(_successLogLevel,
                    "Successfully processed {MessageType} with ID {MessageId} in {ElapsedMs}ms",
                    messageType ?? message.GetType().Name, message.MessageId, elapsedMs);
            }
        }
        else if (_logger.IsEnabled(LogLevel.Warning))
        {
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _logger.LogWarning(result.Exception,
                "Failed to process {MessageType} with ID {MessageId} in {ElapsedMs}ms: {Reason}",
                messageType ?? message.GetType().Name, message.MessageId, elapsedMs, result.Message);
        }
    }
}
