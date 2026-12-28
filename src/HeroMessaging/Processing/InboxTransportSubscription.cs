using HeroMessaging.Utilities;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Idempotency;

namespace HeroMessaging.Processing;

/// <summary>
/// Subscribes a transport queue to a durable, idempotent inbox.
/// </summary>
public static class InboxTransportSubscription
{
    /// <summary>
    /// Acknowledges a delivery only after the inbox write (and any enclosing transaction) commits.
    /// The inbox processor must use durable storage and be started so persisted entries can be processed.
    /// </summary>
    public static Task<ITransportConsumer> SubscribeAsync<TMessage>(
        IMessageTransport transport,
        TransportAddress source,
        IInboxProcessor inbox,
        IMessageSerializer serializer,
        InboxOptions? inboxOptions = null,
        ConsumerOptions? consumerOptions = null,
        CancellationToken cancellationToken = default)
        where TMessage : class, IMessage
    {
        CompatibilityHelpers.ThrowIfNull(transport);
        CompatibilityHelpers.ThrowIfNull(inbox);
        CompatibilityHelpers.ThrowIfNull(serializer);

        inboxOptions ??= new InboxOptions();
        if (!inboxOptions.RequireIdempotency)
            throw new ArgumentException("Inbox transport subscriptions require idempotency.", nameof(inboxOptions));

        var baseOptions = consumerOptions ?? ConsumerOptions.Default;
        var retry = baseOptions.MessageRetryPolicy;
        var properties = baseOptions.Properties is null
            ? []
            : new Dictionary<string, object>(baseOptions.Properties);
        properties[IdempotentMessageTransportDecorator.BypassPropertyKey] = true;

        var options = baseOptions with
        {
            AutoAcknowledge = false,
            RequeueOnFailure = true,
            Properties = properties,
            // Inbox intake failures (for example storage unavailable) must not reject a delivery:
            // keep requeueing, with the configured backoff between attempts. A RabbitMQ quorum queue's
            // own delivery limit still applies; disable or raise it for Inbox queues.
            MessageRetryPolicy = new RetryPolicy
            {
                MaxAttempts = -1,
                InitialDelay = retry.InitialDelay,
                MaxDelay = retry.MaxDelay,
                UseExponentialBackoff = retry.UseExponentialBackoff,
                AttemptTimeout = retry.AttemptTimeout
            }
        };

        return transport.SubscribeAsync(source, async (envelope, context, token) =>
        {
            if (!Guid.TryParse(envelope.MessageId, out var messageId))
            {
                await context.DeadLetterAsync("Invalid transport message ID", token).ConfigureAwait(false);
                return;
            }
            if (!string.Equals(envelope.ContentType, serializer.ContentType, StringComparison.OrdinalIgnoreCase))
            {
                await context.DeadLetterAsync("Unexpected content type", token).ConfigureAwait(false);
                return;
            }

            TMessage? message;
            try
            {
                message = await serializer.DeserializeAsync<TMessage>(envelope.Body.ToArray(), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await context.DeadLetterAsync("Invalid message payload", token).ConfigureAwait(false);
                return;
            }

            if (message is null || message.MessageId != messageId)
            {
                await context.DeadLetterAsync("Transport and message body IDs do not match", token).ConfigureAwait(false);
                return;
            }

            await inbox.ProcessIncomingAsync(message, inboxOptions, token).ConfigureAwait(false);
            await context.AcknowledgeAsync(token).ConfigureAwait(false);
        }, options, cancellationToken);
    }
}
