using System.Diagnostics;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Processing.Decorators;

namespace HeroMessaging.Observability.OpenTelemetry;

/// <summary>
/// Decorator that adds OpenTelemetry instrumentation to message processing
/// </summary>
public class OpenTelemetryDecorator(IMessageProcessor inner, TimeProvider timeProvider) : MessageProcessorDecorator(inner)
{
    private readonly IMessageProcessor _innerProcessor = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        var messageType = message.GetType().Name;
        var startTime = _timeProvider.GetTimestamp();

        // Capture caller Activity so we restore ExecutionContext across sync and async exits.
        var previousActivity = Activity.Current;

        // Start OpenTelemetry activity for message processing
        var activity = HeroMessagingInstrumentation.StartProcessActivity(message, context.Component);

        // Add retry count if applicable
        if (context.RetryCount > 0 && activity != null)
        {
            activity.SetTag("messaging.retry_count", context.RetryCount);
        }

        ValueTask<ProcessingResult> pending;
        try
        {
            pending = _innerProcessor.ProcessAsync(message, context, cancellationToken);
        }
        catch (Exception ex)
        {
            using (activity)
            {
                RecordException(activity, messageType, startTime, ex);
            }

            if (activity is not null)
            {
                Activity.Current = previousActivity;
            }
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            using (activity)
            {
                RecordOutcome(activity, messageType, startTime, result);
            }

            if (activity is not null)
            {
                Activity.Current = previousActivity;
            }
            return new ValueTask<ProcessingResult>(result);
        }

        var continuation = CompleteAsync(pending, activity, messageType, startTime);
        if (activity is not null)
        {
            Activity.Current = previousActivity;
        }
        return continuation;
    }

    private async ValueTask<ProcessingResult> CompleteAsync(
        ValueTask<ProcessingResult> pending,
        Activity? activity,
        string messageType,
        long startTime)
    {
        using (activity)
        {
            try
            {
                var result = await pending.ConfigureAwait(false);
                RecordOutcome(activity, messageType, startTime, result);
                return result;
            }
            catch (Exception ex)
            {
                RecordException(activity, messageType, startTime, ex);
                throw;
            }
        }
    }

    private void RecordOutcome(Activity? activity, string messageType, long startTime, ProcessingResult result)
    {
        var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

        // Record processing duration metric
        HeroMessagingInstrumentation.RecordProcessingDuration(messageType, elapsedMs);

        if (!result.Success)
        {
            // Record failure and set activity status
            var reason = result.Message ?? result.Exception?.Message ?? "Unknown";
            HeroMessagingInstrumentation.RecordMessageFailed(messageType, reason);

            if (result.Exception != null)
            {
                HeroMessagingInstrumentation.SetError(activity, result.Exception);
            }
            else
            {
                activity?.SetStatus(ActivityStatusCode.Error, reason);
            }
        }
    }

    private void RecordException(Activity? activity, string messageType, long startTime, Exception ex)
    {
        var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

        // Record failure and set activity error status
        HeroMessagingInstrumentation.RecordMessageFailed(messageType, ex.Message);
        HeroMessagingInstrumentation.SetError(activity, ex);

        // Record processing duration even for failures
        HeroMessagingInstrumentation.RecordProcessingDuration(messageType, elapsedMs);
    }
}
