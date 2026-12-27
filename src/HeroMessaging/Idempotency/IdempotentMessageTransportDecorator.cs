using System.Runtime.ExceptionServices;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Idempotency.KeyGeneration;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HeroMessaging.Idempotency;

/// <summary>
/// Decorates an <see cref="IMessageTransport"/> so subscribed consumers deduplicate deliveries through
/// <see cref="IdempotencyDecorator"/> when an <see cref="IIdempotencyStore"/> and <see cref="IIdempotencyPolicy"/>
/// are registered.
/// </summary>
internal class IdempotentMessageTransportDecorator : IMessageTransport
{
    internal const string BypassPropertyKey = "HeroMessaging.Idempotency.BypassTransportConsumer";

    private readonly IMessageTransport _inner;
    private readonly IIdempotencyStore _store;
    private readonly IIdempotencyPolicy _policy;
    private readonly ILogger<IdempotencyDecorator> _logger;
    private readonly TimeProvider _timeProvider;

    private IdempotentMessageTransportDecorator(
        IMessageTransport inner,
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        ILogger<IdempotencyDecorator> logger,
        TimeProvider timeProvider)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    internal static IMessageTransport WrapIfConfigured(IMessageTransport inner, IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (inner is IdempotentMessageTransportDecorator)
        {
            return inner;
        }

        var store = serviceProvider.GetService<IIdempotencyStore>();
        var policy = serviceProvider.GetService<IIdempotencyPolicy>();
        if (store is null || policy is null)
        {
            return inner;
        }

        var logger = serviceProvider.GetService<ILogger<IdempotencyDecorator>>()
            ?? NullLogger<IdempotencyDecorator>.Instance;
        var timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

        return inner switch
        {
            IConfirmedQueueTransport queue and IConfirmedPublishTransport publish =>
                new ConfirmedQueueAndPublishIdempotentTransportDecorator(queue, publish, store, policy, logger, timeProvider),
            IConfirmedQueueTransport queue =>
                new ConfirmedQueueIdempotentTransportDecorator(queue, store, policy, logger, timeProvider),
            IConfirmedPublishTransport publish =>
                new ConfirmedPublishIdempotentTransportDecorator(publish, store, policy, logger, timeProvider),
            _ => new IdempotentMessageTransportDecorator(inner, store, policy, logger, timeProvider)
        };
    }

    public string Name => _inner.Name;

    public TransportState State => _inner.State;

    public event EventHandler<TransportStateChangedEventArgs>? StateChanged
    {
        add => _inner.StateChanged += value;
        remove => _inner.StateChanged -= value;
    }

    public event EventHandler<TransportErrorEventArgs>? Error
    {
        add => _inner.Error += value;
        remove => _inner.Error -= value;
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
        => _inner.ConnectAsync(cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => _inner.DisconnectAsync(cancellationToken);

    public Task SendAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default)
        => _inner.SendAsync(destination, envelope, cancellationToken);

    public Task PublishAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default)
        => _inner.PublishAsync(topic, envelope, cancellationToken);

    public Task<ITransportConsumer> SubscribeAsync(
        TransportAddress source,
        Func<TransportEnvelope, MessageContext, CancellationToken, Task> handler,
        ConsumerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var effectiveOptions = options ?? ConsumerOptions.Default;
        if (effectiveOptions.Properties is not null &&
            effectiveOptions.Properties.TryGetValue(BypassPropertyKey, out var bypass) &&
            bypass is true)
        {
            return _inner.SubscribeAsync(source, handler, options, cancellationToken);
        }

        var consumerScope = BuildConsumerScope(source, effectiveOptions);
        var decorator = new IdempotencyDecorator(
            new TransportConsumerHandlerStep(handler, effectiveOptions),
            new CommitDeferredIdempotencyStore(_store),
            new ConsumerScopedIdempotencyPolicy(_policy, consumerScope),
            _logger,
            _timeProvider);

        async Task IdempotentHandler(TransportEnvelope envelope, MessageContext messageContext, CancellationToken token)
        {
            IdempotencyCommitScope.ClearAmbient();

            if (string.IsNullOrWhiteSpace(envelope.MessageId))
            {
                await handler(envelope, messageContext, token).ConfigureAwait(false);
                return;
            }

            var control = new IdempotencyExecutionControl();
            var envelopeMessage = new TransportEnvelopeMessage(envelope);
            var processingContext = new ProcessingContext(nameof(IdempotentMessageTransportDecorator))
                .WithMetadata(IdempotencyExecutionControl.MetadataKey, control)
                .WithMetadata(TransportConsumerState.MetadataKey, new TransportConsumerState(envelope, messageContext, control))
                .WithMetadata("TransportMessageId", envelope.MessageId);

            var result = await decorator.ProcessAsync(envelopeMessage, processingContext, token).ConfigureAwait(false);
            if (!result.Success)
            {
                ExceptionDispatchInfo.Capture(result.Exception
                    ?? new InvalidOperationException(result.Message ?? $"Transport consumer failed for message {envelope.MessageId}")).Throw();
            }

            if (!control.HandlerInvoked && !effectiveOptions.AutoAcknowledge)
            {
                await messageContext.AcknowledgeAsync(token).ConfigureAwait(false);
            }
        }

        return _inner.SubscribeAsync(source, IdempotentHandler, options, cancellationToken);
    }

    public Task ConfigureTopologyAsync(TransportTopology topology, CancellationToken cancellationToken = default)
        => _inner.ConfigureTopologyAsync(topology, cancellationToken);

    public Task<TransportHealth> GetHealthAsync(CancellationToken cancellationToken = default)
        => _inner.GetHealthAsync(cancellationToken);

    public ValueTask DisposeAsync()
        => _inner.DisposeAsync();

    private static string BuildConsumerScope(TransportAddress source, ConsumerOptions options)
    {
        var baseScope = $"consumer:{source.Type}:{source.Name}";
        if (!string.IsNullOrWhiteSpace(options.ConsumerGroup))
        {
            return $"{baseScope}:group:{options.ConsumerGroup}";
        }

        if (source.Type == TransportAddressType.Topic)
        {
            var subscriber = !string.IsNullOrWhiteSpace(options.ConsumerId)
                ? options.ConsumerId
                : Guid.NewGuid().ToString("N");
            return $"{baseScope}:subscriber:{subscriber}";
        }

        // Competing queue consumers share one key across instances regardless of auto-generated ConsumerId.
        return baseScope;
    }

    private enum DispositionState
    {
        None,
        Acknowledged,
        NotAcknowledged
    }

    private sealed class TransportConsumerState(
        TransportEnvelope envelope,
        MessageContext messageContext,
        IdempotencyExecutionControl control)
    {
        public const string MetadataKey = "HeroMessaging.Idempotency.TransportConsumerState";
        public TransportEnvelope Envelope { get; } = envelope;
        public MessageContext MessageContext { get; } = messageContext;
        public IdempotencyExecutionControl Control { get; } = control;
    }

    private sealed class TransportConsumerHandlerStep(
        Func<TransportEnvelope, MessageContext, CancellationToken, Task> handler,
        ConsumerOptions options) : IMessageProcessor
    {
        public async ValueTask<ProcessingResult> ProcessAsync(
            IMessage message,
            ProcessingContext context,
            CancellationToken cancellationToken = default)
        {
            var state = (TransportConsumerState)context.Metadata[TransportConsumerState.MetadataKey];
            state.Control.HandlerInvoked = true;
            var disposition = DispositionState.None;
            var original = state.MessageContext;

            var trackedContext = original with
            {
                Acknowledge = async ct =>
                {
                    try
                    {
                        if (original.Acknowledge is not null)
                        {
                            await original.Acknowledge(ct).ConfigureAwait(false);
                        }

                        disposition = DispositionState.Acknowledged;
                    }
                    catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
                    {
                        IdempotencyFailureClassifier.MarkNonCacheable(ex);
                        throw;
                    }
                },
                Reject = async (requeue, ct) =>
                {
                    disposition = DispositionState.NotAcknowledged;
                    try
                    {
                        if (original.Reject is not null)
                        {
                            await original.Reject(requeue, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
                    {
                        IdempotencyFailureClassifier.MarkNonCacheable(ex);
                        throw;
                    }
                },
                Defer = async (delay, ct) =>
                {
                    disposition = DispositionState.NotAcknowledged;
                    try
                    {
                        if (original.Defer is not null)
                        {
                            await original.Defer(delay, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
                    {
                        IdempotencyFailureClassifier.MarkNonCacheable(ex);
                        throw;
                    }
                },
                DeadLetter = async (reason, ct) =>
                {
                    disposition = DispositionState.NotAcknowledged;
                    try
                    {
                        if (original.DeadLetter is not null)
                        {
                            await original.DeadLetter(reason, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
                    {
                        IdempotencyFailureClassifier.MarkNonCacheable(ex);
                        throw;
                    }
                }
            };

            try
            {
                await handler(state.Envelope, trackedContext, cancellationToken).ConfigureAwait(false);
                if (disposition == DispositionState.NotAcknowledged ||
                    (disposition == DispositionState.None && !options.AutoAcknowledge))
                {
                    state.Control.SuppressSuccessCaching = true;
                }

                return ProcessingResult.Successful();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
            {
                if (disposition == DispositionState.Acknowledged)
                {
                    IdempotencyFailureClassifier.MarkNonCacheable(ex);
                }

                return ProcessingResult.Failed(ex);
            }
        }
    }

    private sealed class ConsumerScopedIdempotencyPolicy(IIdempotencyPolicy inner, string consumerScope)
        : IIdempotencyPolicy, IIdempotencyKeyGenerator
    {
        public TimeSpan SuccessTtl => inner.SuccessTtl;
        public TimeSpan FailureTtl => inner.FailureTtl;
        public bool CacheFailures => inner.CacheFailures;
        public IIdempotencyKeyGenerator KeyGenerator => this;
        public bool IsIdempotentFailure(Exception exception) => inner.IsIdempotentFailure(exception);

        public string GenerateKey(IMessage message, ProcessingContext context)
        {
            var baseKey = message is TransportEnvelopeMessage { HasGuidMessageId: false } envMsg &&
                inner.KeyGenerator is MessageIdKeyGenerator
                ? $"idempotency:{envMsg.RawMessageId}"
                : inner.KeyGenerator.GenerateKey(message, context);
            return $"{baseKey}:{consumerScope}";
        }
    }

    private sealed class TransportEnvelopeMessage : IMessage
    {
        public TransportEnvelopeMessage(TransportEnvelope envelope)
        {
            HasGuidMessageId = Guid.TryParse(envelope.MessageId, out var id);
            MessageId = HasGuidMessageId ? id : Guid.Empty;
            RawMessageId = envelope.MessageId;
            Timestamp = envelope.Timestamp;
            CorrelationId = envelope.CorrelationId;
            CausationId = envelope.CausationId;
            Metadata = envelope.Headers is { Count: > 0 } ? new Dictionary<string, object>(envelope.Headers) : null;
        }

        public bool HasGuidMessageId { get; }
        public string RawMessageId { get; }
        public Guid MessageId { get; }
        public DateTimeOffset Timestamp { get; }
        public string? CorrelationId { get; }
        public string? CausationId { get; }
        public Dictionary<string, object>? Metadata { get; }
    }

    private sealed class ConfirmedQueueIdempotentTransportDecorator(
        IConfirmedQueueTransport inner,
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        ILogger<IdempotencyDecorator> logger,
        TimeProvider timeProvider)
        : IdempotentMessageTransportDecorator(inner, store, policy, logger, timeProvider), IConfirmedQueueTransport
    {
        public Task SendConfirmedAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default)
            => inner.SendConfirmedAsync(destination, envelope, cancellationToken);
    }

    private sealed class ConfirmedPublishIdempotentTransportDecorator(
        IConfirmedPublishTransport inner,
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        ILogger<IdempotencyDecorator> logger,
        TimeProvider timeProvider)
        : IdempotentMessageTransportDecorator(inner, store, policy, logger, timeProvider), IConfirmedPublishTransport
    {
        public Task PublishConfirmedAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default)
            => inner.PublishConfirmedAsync(topic, envelope, cancellationToken);
    }

    private sealed class ConfirmedQueueAndPublishIdempotentTransportDecorator(
        IConfirmedQueueTransport queueInner,
        IConfirmedPublishTransport publishInner,
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        ILogger<IdempotencyDecorator> logger,
        TimeProvider timeProvider)
        : IdempotentMessageTransportDecorator(queueInner, store, policy, logger, timeProvider),
            IConfirmedQueueTransport,
            IConfirmedPublishTransport
    {
        public Task SendConfirmedAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default)
            => queueInner.SendConfirmedAsync(destination, envelope, cancellationToken);

        public Task PublishConfirmedAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default)
            => publishInner.PublishConfirmedAsync(topic, envelope, cancellationToken);
    }
}
