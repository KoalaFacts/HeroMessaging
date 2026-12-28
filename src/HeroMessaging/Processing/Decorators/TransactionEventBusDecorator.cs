using System.Data;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Idempotency;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Configuration marker registered when per-handler event transactions are enabled via <c>WithTransactions</c>.
/// </summary>
internal sealed record EventTransactionOptions(IsolationLevel IsolationLevel);

/// <summary>
/// Decorator that passes event publishing through to the inner <see cref="IEventBus"/>.
/// Per-handler transactions execute inside the <see cref="EventBus"/> processing pipeline via
/// <see cref="EventHandlerTransactionDecorator"/> so each handler runs in its own transaction
/// and deferred idempotency success records are written only after commit.
/// </summary>
public class TransactionEventBusDecorator : IEventBus, IHandlerCancellableEventPublisher
{
    private readonly IEventBus _inner;
    private readonly ILogger<TransactionEventBusDecorator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransactionEventBusDecorator"/> class.
    /// </summary>
    public TransactionEventBusDecorator(
        IEventBus inner,
        IUnitOfWorkFactory unitOfWorkFactory,
        ILogger<TransactionEventBusDecorator> logger,
        IsolationLevel defaultIsolationLevel = IsolationLevel.ReadCommitted)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        CompatibilityHelpers.ThrowIfNull(unitOfWorkFactory);
        if (!CompatibilityHelpers.IsEnumDefined(defaultIsolationLevel))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultIsolationLevel), defaultIsolationLevel, "Invalid isolation level.");
        }

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Gets is running.
    /// </summary>
    public bool IsRunning => _inner.IsRunning;
    /// <summary>
    /// Executes publish async.
    /// </summary>

    public async Task PublishAsync(IEvent @event, CancellationToken cancellationToken = default)
    {
        // Note: For events, we might want to handle transactions per handler instead of per event
        // This ensures that if one handler fails, others can still succeed
        // We'll let the inner event bus handle individual handler transactions

        _logger.LogDebug("Publishing event {EventType} with ID {EventId}",
            @event.GetType().Name, @event.MessageId);

        await _inner.PublishAsync(@event, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Event {EventType} with ID {EventId} published successfully",
            @event.GetType().Name, @event.MessageId);
    }
    /// <summary>
    /// Executes get metrics.
    /// </summary>

    public IEventBusMetrics GetMetrics() => _inner.GetMetrics();

    /// <inheritdoc />
    public Task<EventPublishReceipt> PublishAndWaitAsync(IEvent @event, CancellationToken cancellationToken = default)
        => _inner.PublishAndWaitAsync(@event, cancellationToken);

    /// <inheritdoc />
    Task<EventPublishReceipt> IHandlerCancellableEventPublisher.PublishAndWaitWithHandlerCancellationAsync(
        IEvent @event, CancellationToken cancellationToken)
        => _inner is IHandlerCancellableEventPublisher inner
            ? inner.PublishAndWaitWithHandlerCancellationAsync(@event, cancellationToken)
            : _inner.PublishAndWaitAsync(@event, cancellationToken);
}

/// <summary>
/// Pipeline decorator that executes an individual event handler inside a database transaction
/// and defers any nested idempotency success records until the transaction commits.
/// </summary>
internal sealed class EventHandlerTransactionDecorator(
    IMessageProcessor inner,
    ITransactionExecutor transactionExecutor,
    IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) : MessageProcessorDecorator(inner)
{
    private readonly ITransactionExecutor _transactionExecutor = transactionExecutor ?? throw new ArgumentNullException(nameof(transactionExecutor));
    private readonly IsolationLevel _isolationLevel = isolationLevel;

    /// <inheritdoc />
    public override async ValueTask<ProcessingResult> ProcessAsync(
        Abstractions.Messages.IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        var handlerName = context.Handler?.GetType().Name ?? message.GetType().Name;
        var operationName = $"event handler {handlerName} with ID {message.MessageId}";
        var scope = IdempotencyCommitScope.Begin();
        ProcessingResult result;
        try
        {
            result = await _transactionExecutor.ExecuteInTransactionAsync(
                async ct =>
                {
                    var innerResult = await _inner.ProcessAsync(message, context, ct).ConfigureAwait(false);
                    if (!innerResult.Success)
                    {
                        throw new HandlerProcessingFailureException(innerResult);
                    }

                    return innerResult;
                },
                operationName,
                _isolationLevel,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HandlerProcessingFailureException ex)
        {
            return ex.Result;
        }
        catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
        {
            // Transaction-layer failures (begin/commit/rollback) are infrastructure failures, not deterministic
            // business failures, so IdempotencyDecorator must never cache them even if the type is e.g. InvalidOperationException.
            IdempotencyFailureClassifier.MarkNonCacheable(ex);
            return ProcessingResult.Failed(ex, $"Transaction failed for {operationName}");
        }
        finally
        {
            IdempotencyCommitScope.End(scope);
        }

        if (scope is not null)
        {
            await scope.CompleteAsync().ConfigureAwait(false);
        }

        return result;
    }

    private sealed class HandlerProcessingFailureException(ProcessingResult result)
        : Exception(result.Message, result.Exception)
    {
        public ProcessingResult Result { get; } = result;
    }
}

/// <summary>
/// Transaction-aware event handler wrapper that provides individual transaction context per handler
/// </summary>
public class TransactionEventHandlerWrapper<TEvent>(
    Func<TEvent, CancellationToken, Task> handler,
    ITransactionExecutor transactionExecutor,
    IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) where TEvent : IEvent
{
    private readonly Func<TEvent, CancellationToken, Task> _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    /// <summary>
    /// Represents transaction executor.
    /// </summary>
    private readonly ITransactionExecutor _transactionExecutor = transactionExecutor ?? throw new ArgumentNullException(nameof(transactionExecutor));
    private readonly IsolationLevel _isolationLevel = isolationLevel;
    /// <summary>
    /// Executes handle async.
    /// </summary>

    public async Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default)
    {
        var scope = IdempotencyCommitScope.Begin();
        try
        {
            await _transactionExecutor.ExecuteInTransactionAsync(
                async ct => await _handler(@event, ct).ConfigureAwait(false),
                $"event handler {typeof(TEvent).Name} with ID {@event.MessageId}",
                _isolationLevel,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            IdempotencyCommitScope.End(scope);
        }

        if (scope is not null)
        {
            await scope.CompleteAsync().ConfigureAwait(false);
        }
    }
}
