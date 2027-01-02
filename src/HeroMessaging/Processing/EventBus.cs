using System.Collections.Concurrent;
using System.Collections.Immutable;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Metrics;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Idempotency;
using HeroMessaging.Processing.Decorators;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Event bus implementation using a bounded <see cref="Channel{T}"/>-backed worker engine and pipeline architecture.
/// Caches handler dispatch and pipelines while preserving per-event decorator lifetimes.
/// </summary>
public class EventBus : IEventBus, IHandlerCancellableEventPublisher, IAsyncDisposable
{
    private const int ClosedBit = unchecked((int)0x80000000);
    private static readonly object AbortedSentinel = new();

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EventBus> _logger;
    private readonly MessageProcessingPipelineBuilder _pipelineBuilder;
    private readonly int _maxPooledEnvelopes;
    private readonly int _maxDegreeOfParallelism;
    private readonly bool _canCachePipelines;
#if NETCOREAPP3_0_OR_GREATER
    private readonly bool _useGeneratedDispatch;
#endif

    private readonly Channel<EventEnvelope> _channel;
    private readonly int _boundedCapacity;
#if NET9_0_OR_GREATER
    private readonly Lock _waitersLock = new();
#else
    private readonly object _waitersLock = new();
#endif
    private readonly LinkedList<TaskCompletionSource<bool>> _waiters = new();
    private readonly TaskCompletionSource<bool> _workersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _faultException;

    private int _inFlight;
    private int _waitingProducers;
    private int _writerState;
    private int _startedWorkers;
    private int _concurrencyBudget;
    private int _runningWorkers;
    private int _idleWorkers;

    private readonly ConcurrentDictionary<Type, EventTypeDispatch?> _eventDispatches = new();
    private EventTypeDispatch? _lastEventDispatch;
    private readonly Func<Type, EventTypeDispatch?> _createEventDispatch;
    private readonly Func<Type, EventTypeDispatch?>? _createDynamicEventDispatch;

    // 1-slot fast cache + FIFO queue pool for EventEnvelope (100% hit rate when pool is non-empty)
    private EventEnvelope? _fastEnvelope;
    private readonly ConcurrentQueue<EventEnvelope> _envelopeQueue = new();
    private int _pooledEnvelopeCount;

    // Lock-free metrics using Interlocked
    private long _publishedCount;
    private long _failedCount;
    private int _registeredHandlers;

    /// <summary>
    /// Initializes a new instance of the <see cref="EventBus"/> class with configurable in-process capacity limits.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic event handler dispatch uses MakeGenericType/MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public EventBus(IServiceProvider serviceProvider, ILogger<EventBus>? logger = null, EventBusOptions? options = null)
#if NETCOREAPP3_0_OR_GREATER
        : this(serviceProvider, !RuntimeFeature.IsDynamicCodeSupported, CreateDynamicEventDispatchFor, logger, options)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic event handler dispatch uses MakeGenericType/MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    internal EventBus(IServiceProvider serviceProvider, bool useGeneratedDispatch, ILogger<EventBus>? logger = null, EventBusOptions? options = null)
        : this(serviceProvider, useGeneratedDispatch, CreateDynamicEventDispatchFor, logger, options)
    {
    }

    private EventBus(
        IServiceProvider serviceProvider,
        bool useGeneratedDispatch,
        Func<EventBus, Type, EventTypeDispatch>? createDynamicEventDispatch,
        ILogger<EventBus>? logger,
        EventBusOptions? options)
#endif
    {
        var settings = EventBusSettings.Resolve(options ?? new EventBusOptions(), Environment.ProcessorCount);
        _serviceProvider = serviceProvider;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<EventBus>.Instance;
        _pipelineBuilder = new MessageProcessingPipelineBuilder(serviceProvider);
        _maxPooledEnvelopes = settings.MaxPooledEnvelopes;
        _maxDegreeOfParallelism = settings.MaxDegreeOfParallelism;
        _boundedCapacity = settings.BoundedCapacity;
#if NETCOREAPP3_0_OR_GREATER
        _useGeneratedDispatch = useGeneratedDispatch;
        _createDynamicEventDispatch = createDynamicEventDispatch is null ? null : eventType => createDynamicEventDispatch(this, eventType);
#else
        _createDynamicEventDispatch = CreateDynamicEventDispatch;
#endif
        _createEventDispatch = CreateEventDispatch;

        var isService = serviceProvider.GetService<IServiceProviderIsService>();
        _canCachePipelines = isService is not null
            && !isService.IsService(typeof(IMetricsCollector))
            && !isService.IsService(typeof(IMessageValidator))
            && !isService.IsService(typeof(IIdempotencyStore))
            && !isService.IsService(typeof(IIdempotencyPolicy))
            && !isService.IsService(typeof(IErrorHandler))
            && !isService.IsService(typeof(EventTransactionOptions));

        // Configure default pipeline
        ConfigurePipeline();

        _channel = Channel.CreateUnbounded<EventEnvelope>(new UnboundedChannelOptions
        {
            // TryAcquireInlineSlot and ReleaseInlineSlot call _channel.Reader.TryPeek(out _)
            // concurrently with worker reads even when MaxDegreeOfParallelism == 1.
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    private volatile bool _isRunning = true;

#if NETCOREAPP3_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="EventBus"/> that dispatches exclusively through generated handlers.
    /// </summary>
    public static EventBus CreateAot(IServiceProvider serviceProvider, ILogger<EventBus>? logger = null, EventBusOptions? options = null) =>
        new(serviceProvider, useGeneratedDispatch: true, createDynamicEventDispatch: null, logger, options);
#endif

    /// <summary>
    /// Gets or sets is running.
    /// </summary>
    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }

    private void ConfigurePipeline()
    {
        if (_serviceProvider.GetService<HeroMessaging.Abstractions.Observability.IOpenTelemetryPipelineDecoratorFactory>() is not null)
        {
            _pipelineBuilder.UseOpenTelemetry();
        }

        _pipelineBuilder
            .UseMetrics()           // Outermost - collect metrics for everything
            .UseLogging()           // Log the entire process
            .UseCorrelation()       // Track correlation/causation for choreography
            .UseValidation()        // Validate before processing
            .UseIdempotency()       // Suppress redelivered events per handler when WithIdempotency is configured
            .UseErrorHandling()     // Handle errors with dead letter queue
            .UseRetry();            // Innermost - retry the actual processing

        if (_serviceProvider.GetService<EventTransactionOptions>() is { } eventTransactionOptions)
        {
            _pipelineBuilder.UseEventHandlerTransaction(eventTransactionOptions.IsolationLevel);
        }
    }

    /// <summary>
    /// Executes publish async.
    /// </summary>
    public Task PublishAsync(IEvent @event, CancellationToken cancellationToken = default)
    {
        // Return early if already cancelled - graceful handling
        if (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Publish cancelled before processing");
            return Task.CompletedTask;
        }

        var eventType = @event.GetType();
        var dispatch = GetEventDispatch(eventType);
        if (dispatch is null)
        {
            _logger.LogDebug("No handlers found for event type {EventType}", eventType.Name);
            return Task.CompletedTask;
        }

        var handlers = dispatch.ResolveHandlers(_serviceProvider);
        if (handlers is object[] handlerArray)
        {
            return PublishArray(dispatch, @event, handlerArray, cancellationToken);
        }

        return PublishEnumerable(dispatch, @event, handlers, cancellationToken);
    }

    private Task PublishArray(EventTypeDispatch dispatch, IEvent @event, object?[] handlers, CancellationToken cancellationToken)
    {
        var handlerCount = 0;
        for (var i = 0; i < handlers.Length; i++)
        {
            var handler = handlers[i];
            if (handler is null) continue;

            var envelope = RentEnvelope();
            envelope.Initialize(@event, handler, dispatch, cancellationToken);

            if (!TryAdmitSync(envelope))
            {
                if (IsClosed())
                {
                    ReturnEnvelope(envelope);
                    return Task.CompletedTask;
                }

                return PublishBackpressureArrayAsync(dispatch, @event, envelope, handlers, i + 1, handlerCount, cancellationToken);
            }

            handlerCount++;
        }

        if (handlerCount == 0)
        {
            _logger.LogDebug("No handlers found for event type {EventType}", dispatch.EventType.Name);
            return Task.CompletedTask;
        }

        Interlocked.Increment(ref _publishedCount);
        UpdateRegisteredHandlers(handlerCount);
        return Task.CompletedTask;
    }

    private async Task PublishBackpressureArrayAsync(
        EventTypeDispatch dispatch,
        IEvent @event,
        EventEnvelope pendingEnvelope,
        object?[] handlers,
        int nextIndex,
        int postedCount,
        CancellationToken cancellationToken)
    {
        var handlerCount = postedCount;
        if (!await TryAdmitWithReturnAsync(pendingEnvelope, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        handlerCount++;

        for (var i = nextIndex; i < handlers.Length; i++)
        {
            var handler = handlers[i];
            if (handler is null) continue;

            var envelope = RentEnvelope();
            envelope.Initialize(@event, handler, dispatch, cancellationToken);

            if (!TryAdmitSync(envelope))
            {
                if (!await TryAdmitWithReturnAsync(envelope, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }

            handlerCount++;
        }

        Interlocked.Increment(ref _publishedCount);
        UpdateRegisteredHandlers(handlerCount);
    }

    private Task PublishEnumerable(EventTypeDispatch dispatch, IEvent @event, IEnumerable<object?> handlers, CancellationToken cancellationToken)
    {
        var enumerator = handlers.GetEnumerator();
        var handlerCount = 0;
        var handedOff = false;
        try
        {
            while (enumerator.MoveNext())
            {
                var handler = enumerator.Current;
                if (handler is null) continue;

                var envelope = RentEnvelope();
                envelope.Initialize(@event, handler, dispatch, cancellationToken);

                if (!TryAdmitSync(envelope))
                {
                    if (IsClosed())
                    {
                        ReturnEnvelope(envelope);
                        return Task.CompletedTask;
                    }

                    handedOff = true;
                    return PublishBackpressureEnumeratorAsync(dispatch, @event, envelope, enumerator, handlerCount, cancellationToken);
                }

                handlerCount++;
            }

            if (handlerCount == 0)
            {
                _logger.LogDebug("No handlers found for event type {EventType}", dispatch.EventType.Name);
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref _publishedCount);
            UpdateRegisteredHandlers(handlerCount);
            return Task.CompletedTask;
        }
        finally
        {
            if (!handedOff)
            {
                enumerator.Dispose();
            }
        }
    }

    private async Task PublishBackpressureEnumeratorAsync(
        EventTypeDispatch dispatch,
        IEvent @event,
        EventEnvelope pendingEnvelope,
        IEnumerator<object?> enumerator,
        int postedCount,
        CancellationToken cancellationToken)
    {
        var handlerCount = postedCount;
        try
        {
            if (!await TryAdmitWithReturnAsync(pendingEnvelope, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            handlerCount++;

            while (enumerator.MoveNext())
            {
                var handler = enumerator.Current;
                if (handler is null) continue;

                var envelope = RentEnvelope();
                envelope.Initialize(@event, handler, dispatch, cancellationToken);

                if (!TryAdmitSync(envelope))
                {
                    if (!await TryAdmitWithReturnAsync(envelope, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                handlerCount++;
            }

            Interlocked.Increment(ref _publishedCount);
            UpdateRegisteredHandlers(handlerCount);
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    private async ValueTask<bool> TryAdmitWithReturnAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            if (await TryAdmitAsync(envelope, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }
        catch
        {
            ReturnEnvelope(envelope);
            throw;
        }

        ReturnEnvelope(envelope);
        return false;
    }

    /// <inheritdoc />
    public Task<EventPublishReceipt> PublishAndWaitAsync(IEvent @event, CancellationToken cancellationToken = default)
        // The caller's token cancels waiting, not handler execution or pending admission.
        => PublishAndWaitCore(@event, CancellationToken.None, cancellationToken);

    /// <inheritdoc />
    Task<EventPublishReceipt> IHandlerCancellableEventPublisher.PublishAndWaitWithHandlerCancellationAsync(
        IEvent @event, CancellationToken cancellationToken)
        => PublishAndWaitCore(@event, cancellationToken, cancellationToken);

    private Task<EventPublishReceipt> PublishAndWaitCore(IEvent @event, CancellationToken handlerToken,
        CancellationToken cancellationToken)
    {
        if (@event is null)
        {
            return Task.FromException<EventPublishReceipt>(new ArgumentNullException(nameof(@event)));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<EventPublishReceipt>(cancellationToken);
        }

        var messageId = @event.MessageId;
        var dispatch = GetEventDispatch(@event.GetType());
        if (dispatch is null)
        {
            return Task.FromResult(new EventPublishReceipt(messageId, []));
        }

        var handlers = dispatch.ResolveHandlers(_serviceProvider);
        if (handlers is object?[] array)
        {
            return PublishAndWaitArray(dispatch, @event, messageId, array, handlerToken, cancellationToken);
        }

        List<object>? handlerList = null;
        foreach (var handler in handlers)
        {
            if (handler is null) continue;
            (handlerList ??= []).Add(handler);
        }

        if (handlerList is null)
        {
            return Task.FromResult(new EventPublishReceipt(messageId, []));
        }

        return PublishAndWaitArray(dispatch, @event, messageId, [.. handlerList], handlerToken, cancellationToken);
    }

    private Task<EventPublishReceipt> PublishAndWaitArray(
        EventTypeDispatch dispatch,
        IEvent @event,
        Guid messageId,
        object?[] handlers,
        CancellationToken handlerToken,
        CancellationToken cancellationToken)
    {
        if (handlers.Length == 1 && handlers[0] is { } singleHandler)
        {
            return PublishAndWaitSingleHandler(dispatch, @event, messageId, singleHandler, handlerToken, cancellationToken);
        }

        var nonNullCount = 0;
        for (var i = 0; i < handlers.Length; i++)
        {
            if (handlers[i] is not null)
            {
                nonNullCount++;
            }
        }

        if (nonNullCount == 0)
        {
            return Task.FromResult(new EventPublishReceipt(messageId, []));
        }

        var receipts = new EventHandlerReceipt[nonNullCount];
        BatchReceiptState? batch = null;
        var slot = 0;

        for (var i = 0; i < handlers.Length; i++)
        {
            var handler = handlers[i];
            if (handler is null) continue;

            var handlerType = handler.GetType();
            if (TryAcquireInlineSlot())
            {
                var previousScope = IdempotencyCommitScope.SuspendAmbient();
                ValueTask<ProcessingResult> processTask;
                Exception? syncException = null;
                try
                {
                    var pipeline = dispatch.CachedPipeline ?? _pipelineBuilder.Build(dispatch.CoreProcessor);
                    var context = new ProcessingContext
                    {
                        Component = "EventBus",
                        Handler = handler,
                        HandlerType = dispatch.HandlerType,
                        Metadata = dispatch.GetMetadata(handlerType)
                    };
                    processTask = pipeline.ProcessAsync(@event, context, handlerToken);
                }
                catch (Exception ex)
                {
                    syncException = ex;
                    processTask = default;
                }
                finally
                {
                    IdempotencyCommitScope.RestoreAmbient(previousScope);
                }

                if (syncException is not null)
                {
                    var receipt = HandleInlineFailure(dispatch, handlerType, syncException);
                    if (batch is not null)
                    {
                        batch.CompleteSlot(slot, receipt);
                    }
                    else
                    {
                        receipts[slot] = receipt;
                    }
                }
                else if (processTask.IsCompletedSuccessfully)
                {
                    var receipt = FinishInlineWithPipeline(dispatch, handlerType, processTask.Result);
                    if (batch is not null)
                    {
                        batch.CompleteSlot(slot, receipt);
                    }
                    else
                    {
                        receipts[slot] = receipt;
                    }
                }
                else
                {
                    batch ??= new BatchReceiptState(messageId, receipts, nonNullCount - slot + 1);
                    _ = CompleteInlineAsync(batch, slot, dispatch, handlerType, processTask);
                }
            }
            else
            {
                batch ??= new BatchReceiptState(messageId, receipts, nonNullCount - slot + 1);
                var envelope = RentEnvelope();
                envelope.Initialize(@event, handler, dispatch, handlerToken);
                envelope.BatchReceipt = batch;
                envelope.BatchIndex = slot;

                if (!TryAdmitSync(envelope))
                {
                    _ = AdmitBatchSlotAsync(envelope, batch, slot, handlerType);
                }
            }

            slot++;
        }

        Interlocked.Increment(ref _publishedCount);
        UpdateRegisteredHandlers(nonNullCount);

        if (batch is null)
        {
            return Task.FromResult(new EventPublishReceipt(messageId, receipts, takeOwnership: true));
        }

        batch.MarkAllScheduled();
        return cancellationToken.CanBeCanceled
            ? batch.Task.WaitAsync(cancellationToken)
            : batch.Task;
    }

    private Task<EventPublishReceipt> PublishAndWaitSingleHandler(
        EventTypeDispatch dispatch,
        IEvent @event,
        Guid messageId,
        object handler,
        CancellationToken handlerToken,
        CancellationToken cancellationToken)
    {
        var handlerType = handler.GetType();
        if (TryAcquireInlineSlot())
        {
            var previousScope = IdempotencyCommitScope.SuspendAmbient();
            EventTypeDispatch.HandlerDispatchCache? handlerCache = null;
            ValueTask<ProcessingResult> processTask;
            Exception? syncException = null;
            try
            {
                handlerCache = dispatch.GetHandlerCache(handlerType);
                var pipeline = dispatch.CachedPipeline ?? _pipelineBuilder.Build(dispatch.CoreProcessor);
                var context = new ProcessingContext
                {
                    Component = "EventBus",
                    Handler = handler,
                    HandlerType = dispatch.HandlerType,
                    Metadata = handlerCache.Metadata
                };
                processTask = pipeline.ProcessAsync(@event, context, handlerToken);
            }
            catch (Exception ex)
            {
                syncException = ex;
                processTask = default;
            }
            finally
            {
                IdempotencyCommitScope.RestoreAmbient(previousScope);
            }

            if (syncException is not null)
            {
                var receipt = HandleInlineFailure(dispatch, handlerType, syncException);
                Interlocked.Increment(ref _publishedCount);
                UpdateRegisteredHandlers(1);
                return Task.FromResult(new EventPublishReceipt(messageId, [receipt], takeOwnership: true));
            }

            if (processTask.IsCompletedSuccessfully)
            {
                var result = processTask.Result;
                if (IsDefaultSuccess(result))
                {
                    ReleaseInlineSlot();
                    Interlocked.Increment(ref _publishedCount);
                    UpdateRegisteredHandlers(1);
                    return Task.FromResult(new EventPublishReceipt(messageId, handlerCache!.SingleSuccessReceiptList, success: true));
                }

                var receipt = FinishInlineWithPipeline(dispatch, handlerType, result);
                Interlocked.Increment(ref _publishedCount);
                UpdateRegisteredHandlers(1);
                return Task.FromResult(new EventPublishReceipt(messageId, [receipt], takeOwnership: true));
            }

            var asyncReceipts = new EventHandlerReceipt[1];
            var asyncBatch = new BatchReceiptState(messageId, asyncReceipts, initialRemaining: 2);
            _ = CompleteInlineAsync(asyncBatch, 0, dispatch, handlerType, processTask);
            Interlocked.Increment(ref _publishedCount);
            UpdateRegisteredHandlers(1);
            asyncBatch.MarkAllScheduled();
            return cancellationToken.CanBeCanceled
                ? asyncBatch.Task.WaitAsync(cancellationToken)
                : asyncBatch.Task;
        }

        var receipts = new EventHandlerReceipt[1];
        var batch = new BatchReceiptState(messageId, receipts, initialRemaining: 2);
        var envelope = RentEnvelope();
        envelope.Initialize(@event, handler, dispatch, handlerToken);
        envelope.BatchReceipt = batch;
        envelope.BatchIndex = 0;

        if (!TryAdmitSync(envelope))
        {
            _ = AdmitBatchSlotAsync(envelope, batch, 0, handlerType);
        }

        Interlocked.Increment(ref _publishedCount);
        UpdateRegisteredHandlers(1);
        batch.MarkAllScheduled();
        return cancellationToken.CanBeCanceled
            ? batch.Task.WaitAsync(cancellationToken)
            : batch.Task;
    }

    private EventHandlerReceipt FinishInlineWithPipeline(EventTypeDispatch dispatch, Type handlerType, ProcessingResult result)
    {
        try
        {
            if (!result.Success && result.Exception != null)
            {
                Interlocked.Increment(ref _failedCount);

                _logger.LogError(result.Exception,
                    "Failed to process event {EventType} with handler {HandlerType}: {Message}",
                    dispatch.EventType.Name,
                    handlerType.Name,
                    result.Message);
            }

            return CreateReceipt(dispatch, handlerType, result);
        }
        finally
        {
            ReleaseInlineSlot();
        }
    }

    private EventHandlerReceipt HandleInlineFailure(EventTypeDispatch dispatch, Type handlerType, Exception exception)
    {
        try
        {
            Interlocked.Increment(ref _failedCount);

            if (exception is not OperationCanceledException)
            {
                FaultBus(exception);
            }

            _logger.LogError(exception,
                "Failed to process event {EventType} with handler {HandlerType}: {Message}",
                dispatch.EventType.Name,
                handlerType.Name,
                exception.Message);

            return CreateReceipt(dispatch, handlerType, ProcessingResult.Failed(exception));
        }
        finally
        {
            ReleaseInlineSlot();
        }
    }

    private async Task CompleteInlineAsync(
        BatchReceiptState batch,
        int slot,
        EventTypeDispatch dispatch,
        Type handlerType,
        ValueTask<ProcessingResult> processTask)
    {
        ProcessingResult result;
        try
        {
            result = await processTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var failureReceipt = HandleInlineFailure(dispatch, handlerType, ex);
            batch.CompleteSlot(slot, failureReceipt);
            return;
        }

        var receipt = FinishInlineWithPipeline(dispatch, handlerType, result);
        batch.CompleteSlot(slot, receipt);
    }

    private async Task AdmitBatchSlotAsync(EventEnvelope envelope, BatchReceiptState batch, int slot, Type handlerType)
    {
        bool accepted;
        try
        {
            accepted = await TryAdmitAsync(envelope, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReturnEnvelope(envelope);
            batch.CompleteSlot(slot, new EventHandlerReceipt(handlerType, EventHandlerStatus.Rejected, ProcessingResult.Failed(ex)));
            return;
        }

        if (!accepted)
        {
            ReturnEnvelope(envelope);
            batch.CompleteSlot(slot, new EventHandlerReceipt(handlerType, EventHandlerStatus.Rejected));
        }
    }

    private bool TryAcquireInlineSlot()
    {
        if (IsClosed() || _channel.Reader.TryPeek(out _))
        {
            return false;
        }

        if (!TryAcquireCapacity())
        {
            return false;
        }

        if (!TryAcquireConcurrencyBudget())
        {
            ReleaseCapacity();
            return false;
        }

        if (!TryEnterWriteGate())
        {
            Interlocked.Decrement(ref _concurrencyBudget);
            ReleaseCapacity();
            return false;
        }

        Interlocked.Increment(ref _runningWorkers);
        ExitWriteGate();
        return true;
    }

    private void ReleaseInlineSlot()
    {
        Interlocked.Decrement(ref _concurrencyBudget);
        ReleaseCapacity();
        if (_channel.Reader.TryPeek(out _))
        {
            EnsureWorkerAvailable();
        }

        if (Interlocked.Decrement(ref _runningWorkers) == 0 &&
            Interlocked.CompareExchange(ref _writerState, 0, 0) == ClosedBit)
        {
            _workersDrained.TrySetResult(true);
        }
    }

    private bool TryAcquireConcurrencyBudget()
    {
        while (true)
        {
            var current = Volatile.Read(ref _concurrencyBudget);
            if (current >= _maxDegreeOfParallelism)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _concurrencyBudget, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private static bool IsDefaultSuccess(ProcessingResult result) =>
        result.Success && result.Message is null && result.Exception is null && result.Data is null;

    private static EventHandlerReceipt CreateReceipt(EventTypeDispatch dispatch, Type handlerType, ProcessingResult result)
    {
        if (result.Success)
        {
            return IsDefaultSuccess(result)
                ? dispatch.GetHandlerCache(handlerType).DefaultSuccessReceipt
                : new EventHandlerReceipt(handlerType, EventHandlerStatus.Succeeded, result);
        }

        if (ReferenceEquals(result.Data, AbortedSentinel))
        {
            return new EventHandlerReceipt(handlerType, EventHandlerStatus.Aborted, ProcessingResult.Failed(result.Exception!));
        }

        return new EventHandlerReceipt(handlerType, EventHandlerStatus.Failed, result);
    }

    private bool IsClosed() => (Volatile.Read(ref _writerState) & ClosedBit) != 0;

    private bool TryEnterWriteGate()
    {
        while (true)
        {
            var state = Volatile.Read(ref _writerState);
            if ((state & ClosedBit) != 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _writerState, state + 1, state) == state)
            {
                return true;
            }
        }
    }

    private void ExitWriteGate()
    {
        if (Interlocked.Decrement(ref _writerState) == ClosedBit)
        {
            OnWritersDrained();
        }
    }

    private void OnWritersDrained()
    {
        _channel.Writer.TryComplete();
        if (Interlocked.CompareExchange(ref _runningWorkers, 0, 0) == 0)
        {
            _workersDrained.TrySetResult(true);
        }
    }

    private bool TryAcquireCapacity()
    {
        while (true)
        {
            var current = Volatile.Read(ref _inFlight);
            if (current >= _boundedCapacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _inFlight, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseCapacity()
    {
        Interlocked.Decrement(ref _inFlight);
        if (Volatile.Read(ref _waitingProducers) > 0)
        {
            WakeOneWaiter();
        }
    }

    private void WakeOneWaiter()
    {
        while (true)
        {
            TaskCompletionSource<bool> waiter;
            lock (_waitersLock)
            {
                var first = _waiters.First;
                if (first is null)
                {
                    return;
                }

                _waiters.RemoveFirst();
                waiter = first.Value;
            }

            if (waiter.TrySetResult(true))
            {
                return;
            }
        }
    }

    private void RejectAllWaiters()
    {
        List<TaskCompletionSource<bool>>? toReject = null;
        lock (_waitersLock)
        {
            while (_waiters.First is { } first)
            {
                _waiters.RemoveFirst();
                (toReject ??= []).Add(first.Value);
            }
        }

        if (toReject is null)
        {
            return;
        }

        for (var i = 0; i < toReject.Count; i++)
        {
            toReject[i].TrySetResult(false);
        }
    }

    private bool RemoveWaiterNode(LinkedListNode<TaskCompletionSource<bool>> node)
    {
        lock (_waitersLock)
        {
            if (node.List is null)
            {
                return false;
            }

            _waiters.Remove(node);
            return true;
        }
    }

    private async ValueTask<bool> AcquireCapacityAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (IsClosed())
            {
                return false;
            }

            if (TryAcquireCapacity())
            {
                return true;
            }

            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var node = new LinkedListNode<TaskCompletionSource<bool>>(waiter);
            lock (_waitersLock)
            {
                _waiters.AddLast(node);
            }

            Interlocked.Increment(ref _waitingProducers);
            try
            {
                if (IsClosed())
                {
                    RemoveWaiterNode(node);
                    waiter.TrySetResult(false);
                    return false;
                }

                if (TryAcquireCapacity())
                {
                    // If WakeOneWaiter already popped this node and won TrySetResult(true), pass the wakeup forward.
                    if (!RemoveWaiterNode(node) && !waiter.TrySetResult(false))
                    {
                        WakeOneWaiter();
                    }

                    return true;
                }

                if (cancellationToken.CanBeCanceled)
                {
                    using var registration = cancellationToken.Register(
                        static state =>
                        {
                            if (state is TaskCompletionSource<bool> tcs)
                            {
                                tcs.TrySetCanceled();
                            }
                        },
                        waiter);
                    try
                    {
                        if (!await waiter.Task.ConfigureAwait(false))
                        {
                            return false;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        RemoveWaiterNode(node);
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
                else
                {
                    if (!await waiter.Task.ConfigureAwait(false))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _waitingProducers);
            }
        }
    }

    private bool TryAdmitSync(EventEnvelope envelope)
    {
        if (IsClosed())
        {
            return false;
        }

        if (!TryAcquireCapacity())
        {
            return false;
        }

        if (!TryEnterWriteGate())
        {
            ReleaseCapacity();
            return false;
        }

        try
        {
            _channel.Writer.TryWrite(envelope);
            Interlocked.MemoryBarrier();
            EnsureWorkerAvailable();
            return true;
        }
        finally
        {
            ExitWriteGate();
        }
    }

    private async ValueTask<bool> TryAdmitAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!await AcquireCapacityAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseCapacity();
            throw new OperationCanceledException(cancellationToken);
        }

        if (!TryEnterWriteGate())
        {
            ReleaseCapacity();
            return false;
        }

        try
        {
            _channel.Writer.TryWrite(envelope);
            Interlocked.MemoryBarrier();
            EnsureWorkerAvailable();
            return true;
        }
        finally
        {
            ExitWriteGate();
        }
    }

    private void EnsureWorkerAvailable()
    {
        if (Volatile.Read(ref _concurrencyBudget) >= _maxDegreeOfParallelism ||
            Volatile.Read(ref _startedWorkers) >= _maxDegreeOfParallelism ||
            Volatile.Read(ref _idleWorkers) > 0)
        {
            return;
        }

        TrySpawnWorker();
    }

    private void TrySpawnWorker()
    {
        while (true)
        {
            var started = Volatile.Read(ref _startedWorkers);
            if (started >= _maxDegreeOfParallelism || Volatile.Read(ref _idleWorkers) > 0)
            {
                return;
            }

            if (!TryAcquireConcurrencyBudget())
            {
                return;
            }

            if (Volatile.Read(ref _startedWorkers) >= _maxDegreeOfParallelism || Volatile.Read(ref _idleWorkers) > 0)
            {
                Interlocked.Decrement(ref _concurrencyBudget);
                return;
            }

            if (Interlocked.CompareExchange(ref _startedWorkers, started + 1, started) == started)
            {
                Interlocked.Increment(ref _runningWorkers);
                var restoreFlow = false;
                AsyncFlowControl flowControl = default;
                if (!ExecutionContext.IsFlowSuppressed())
                {
                    flowControl = ExecutionContext.SuppressFlow();
                    restoreFlow = true;
                }

                try
                {
                    _ = Task.Factory.StartNew(
                        static state => state is EventBus bus ? bus.RunWorkerLoopAsync() : Task.CompletedTask,
                        this,
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach,
                        TaskScheduler.Default);
                }
                catch
                {
                    Interlocked.Decrement(ref _startedWorkers);
                    Interlocked.Decrement(ref _concurrencyBudget);
                    if (Interlocked.Decrement(ref _runningWorkers) == 0 &&
                        Interlocked.CompareExchange(ref _writerState, 0, 0) == ClosedBit)
                    {
                        _workersDrained.TrySetResult(true);
                    }

                    throw;
                }
                finally
                {
                    if (restoreFlow)
                    {
                        flowControl.Undo();
                    }
                }

                return;
            }

            Interlocked.Decrement(ref _concurrencyBudget);
        }
    }

    private async Task RunWorkerLoopAsync()
    {
        var reader = _channel.Reader;
        try
        {
            while (true)
            {
                while (reader.TryRead(out var envelope))
                {
                    if (Volatile.Read(ref _faultException) is { } fault)
                    {
                        AbortEnvelope(envelope, fault);
                        continue;
                    }

                    if (Volatile.Read(ref _startedWorkers) < _maxDegreeOfParallelism &&
                        Volatile.Read(ref _idleWorkers) == 0 &&
                        reader.TryPeek(out _))
                    {
                        TrySpawnWorker();
                    }

                    var pending = ExecuteEnvelope(envelope);
                    if (!pending.IsCompletedSuccessfully)
                    {
                        await pending.ConfigureAwait(false);
                    }
                }

                var trackIdle = Volatile.Read(ref _startedWorkers) < _maxDegreeOfParallelism;
                if (trackIdle)
                {
                    Interlocked.Increment(ref _idleWorkers);
                }

                bool hasMore;
                try
                {
                    hasMore = await reader.WaitToReadAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (trackIdle)
                    {
                        Interlocked.Decrement(ref _idleWorkers);
                    }
                }

                if (!hasMore)
                {
                    return;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _concurrencyBudget);
            if (Interlocked.Decrement(ref _runningWorkers) == 0 &&
                Interlocked.CompareExchange(ref _writerState, 0, 0) == ClosedBit)
            {
                _workersDrained.TrySetResult(true);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateRegisteredHandlers(int count)
    {
        if (Volatile.Read(ref _registeredHandlers) != count)
        {
            Interlocked.Exchange(ref _registeredHandlers, count);
        }
    }

    private EventTypeDispatch? GetEventDispatch(Type eventType)
    {
        var last = Volatile.Read(ref _lastEventDispatch);
        if (last is not null && ReferenceEquals(last.EventType, eventType))
        {
            return last;
        }

        var dispatch = _eventDispatches.TryGetValue(eventType, out var cached)
            ? cached
            : _eventDispatches.GetOrAdd(eventType, _createEventDispatch);
        if (dispatch is not null)
        {
            Volatile.Write(ref _lastEventDispatch, dispatch);
        }

        return dispatch;
    }

    private EventTypeDispatch? CreateEventDispatch(Type eventType)
    {
#if NETCOREAPP3_0_OR_GREATER
        if (_createDynamicEventDispatch is not null && !_useGeneratedDispatch && RuntimeFeature.IsDynamicCodeSupported)
        {
            return _createDynamicEventDispatch(eventType);
        }

        return CreateGeneratedEventDispatch(eventType);
#else
        return _createDynamicEventDispatch!(eventType);
#endif
    }

#if NETCOREAPP3_0_OR_GREATER
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic event handler dispatch uses MakeGenericType/MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    private static EventTypeDispatch CreateDynamicEventDispatchFor(EventBus bus, Type eventType) =>
        bus.CreateDynamicEventDispatch(eventType);
#endif

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic event handler dispatch uses MakeGenericType/MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    private EventTypeDispatch CreateDynamicEventDispatch(Type eventType)
    {
        var handlerType = HandlerTypeCache.GetEventHandlerType(eventType);
        var enumerableHandlerType = typeof(IEnumerable<>).MakeGenericType(handlerType);
        var invoker = EventHandlerInvokerCache.Get(eventType);
        var coreProcessor = new CoreMessageProcessor((message, context, ct) =>
            new ValueTask(invoker(context.Handler!, (IEvent)message, ct)));
        var cachedPipeline = _canCachePipelines ? _pipelineBuilder.Build(coreProcessor) : null;

        return new EventTypeDispatch(
            eventType,
            handlerType,
            sp => (IEnumerable<object?>?)sp.GetService(enumerableHandlerType) ?? Array.Empty<object>(),
            coreProcessor,
            cachedPipeline);
    }

#if NETCOREAPP3_0_OR_GREATER
    private EventTypeDispatch? CreateGeneratedEventDispatch(Type eventType)
    {
        if (_serviceProvider is not IKeyedServiceProvider keyedProvider)
        {
            throw new InvalidOperationException(
                $"No generated handler dispatcher found for event type {eventType.Name}. Use AddGeneratedHandlers for NativeAOT event dispatch.");
        }

        if (keyedProvider.GetKeyedService(
                typeof(Tuple<Func<IServiceProvider, IEnumerable<object>>, Type, Func<object, object, CancellationToken, Task>>),
                (typeof(IEventHandler<>), eventType))
            is Tuple<Func<IServiceProvider, IEnumerable<object>>, Type, Func<object, object, CancellationToken, Task>> generated)
        {
            var invoker = generated.Item3;
            var coreProcessor = new CoreMessageProcessor((message, context, ct) =>
                new ValueTask(invoker(context.Handler!, message, ct)));
            var cachedPipeline = _canCachePipelines ? _pipelineBuilder.Build(coreProcessor) : null;

            return new EventTypeDispatch(
                eventType,
                generated.Item2,
                generated.Item1,
                coreProcessor,
                cachedPipeline);
        }

        return null;
    }
#endif

    private ValueTask ExecuteEnvelope(EventEnvelope envelope)
    {
        // EventBus handlers execute asynchronously in their own independent transaction context, never inside the
        // publisher's transaction; detach any ambient IdempotencyCommitScope.
        IdempotencyCommitScope.ClearAmbient();
        ValueTask<ProcessingResult> processTask;
        try
        {
            var dispatch = envelope.Dispatch;
            var pipeline = dispatch.CachedPipeline ?? _pipelineBuilder.Build(dispatch.CoreProcessor);
            var handlerConcreteType = envelope.Handler.GetType();

            var context = new ProcessingContext
            {
                Component = "EventBus",
                Handler = envelope.Handler,
                HandlerType = dispatch.HandlerType,
                Metadata = dispatch.GetMetadata(handlerConcreteType)
            };

            processTask = pipeline.ProcessAsync(envelope.Event, context, envelope.CancellationToken);
        }
        catch (Exception ex)
        {
            HandleEnvelopeFailure(envelope, ex);
            return default;
        }

        if (processTask.IsCompletedSuccessfully)
        {
            FinishEventWithPipeline(envelope, processTask.Result);
            return default;
        }

        return CompleteEventWithPipelineAsync(envelope, processTask);
    }

    private async ValueTask CompleteEventWithPipelineAsync(EventEnvelope envelope, ValueTask<ProcessingResult> processTask)
    {
        ProcessingResult result;
        try
        {
            result = await processTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandleEnvelopeFailure(envelope, ex);
            return;
        }

        FinishEventWithPipeline(envelope, result);
    }

    private void FinishEventWithPipeline(EventEnvelope envelope, ProcessingResult result)
    {
        try
        {
            if (!result.Success && result.Exception != null)
            {
                Interlocked.Increment(ref _failedCount);

                _logger.LogError(result.Exception,
                    "Failed to process event {EventType} with handler {HandlerType}: {Message}",
                    envelope.Dispatch.EventType.Name,
                    envelope.Handler.GetType().Name,
                    result.Message);
            }

            envelope.Completion?.TrySetResult(result);
            envelope.BatchReceipt?.CompleteSlot(envelope.BatchIndex, CreateReceipt(envelope.Dispatch, envelope.Handler.GetType(), result));
        }
        finally
        {
            ReleaseCapacity();
            ReturnEnvelope(envelope);
        }
    }

    private void AbortEnvelope(EventEnvelope envelope, Exception fault)
    {
        try
        {
            var abortedResult = new ProcessingResult
            {
                Success = false,
                Exception = fault,
                Data = AbortedSentinel
            };
            envelope.Completion?.TrySetResult(abortedResult);
            envelope.BatchReceipt?.CompleteSlot(envelope.BatchIndex, CreateReceipt(envelope.Dispatch, envelope.Handler.GetType(), abortedResult));
        }
        finally
        {
            ReleaseCapacity();
            ReturnEnvelope(envelope);
        }
    }

    private void FaultBus(Exception exception)
    {
        Interlocked.CompareExchange(ref _faultException, exception, null);
        IsRunning = false;

        int newState;
        while (true)
        {
            var state = Volatile.Read(ref _writerState);
            if ((state & ClosedBit) != 0)
            {
                break;
            }

            newState = state | ClosedBit;
            if (Interlocked.CompareExchange(ref _writerState, newState, state) == state)
            {
                RejectAllWaiters();
                if (newState == ClosedBit)
                {
                    OnWritersDrained();
                }

                break;
            }
        }
    }

    private void HandleEnvelopeFailure(EventEnvelope envelope, Exception exception)
    {
        try
        {
            Interlocked.Increment(ref _failedCount);

            var failedResult = ProcessingResult.Failed(exception);
            envelope.Completion?.TrySetResult(failedResult);
            envelope.BatchReceipt?.CompleteSlot(envelope.BatchIndex, CreateReceipt(envelope.Dispatch, envelope.Handler.GetType(), failedResult));
            if (exception is not OperationCanceledException)
            {
                FaultBus(exception);
            }

            _logger.LogError(exception,
                "Failed to process event {EventType} with handler {HandlerType}: {Message}",
                envelope.Dispatch.EventType.Name,
                envelope.Handler.GetType().Name,
                exception.Message);
        }
        finally
        {
            ReleaseCapacity();
            ReturnEnvelope(envelope);
        }
    }

    private EventEnvelope RentEnvelope()
    {
        if (_maxPooledEnvelopes == 0)
        {
            return new EventEnvelope();
        }

        var fast = Interlocked.Exchange(ref _fastEnvelope, null);
        if (fast is not null)
        {
            Interlocked.Decrement(ref _pooledEnvelopeCount);
            return fast;
        }

        if (_envelopeQueue.TryDequeue(out var envelope))
        {
            Interlocked.Decrement(ref _pooledEnvelopeCount);
            return envelope;
        }

        return new EventEnvelope();
    }

    private void ReturnEnvelope(EventEnvelope envelope)
    {
        envelope.Reset();
        if (_maxPooledEnvelopes == 0)
        {
            return;
        }

        if (Interlocked.Increment(ref _pooledEnvelopeCount) > _maxPooledEnvelopes)
        {
            Interlocked.Decrement(ref _pooledEnvelopeCount);
            return;
        }

        if (Interlocked.CompareExchange(ref _fastEnvelope, envelope, null) is null)
        {
            return;
        }

        _envelopeQueue.Enqueue(envelope);
    }

    /// <summary>
    /// Executes get metrics.
    /// </summary>
    public IEventBusMetrics GetMetrics()
    {
        return new EventBusMetrics
        {
            PublishedCount = Interlocked.Read(ref _publishedCount),
            FailedCount = Interlocked.Read(ref _failedCount),
            RegisteredHandlers = Volatile.Read(ref _registeredHandlers)
        };
    }

    private sealed class EventBusMetrics : IEventBusMetrics
    {
        public long PublishedCount { get; init; }
        public long FailedCount { get; init; }
        public int RegisteredHandlers { get; init; }
    }

    private sealed class EventTypeDispatch
    {
        private HandlerDispatchCache? _singleHandlerCache;
        private ConcurrentDictionary<Type, HandlerDispatchCache>? _multiHandlerCache;
        private readonly Func<Type, HandlerDispatchCache> _createHandlerCache;

        public EventTypeDispatch(
            Type eventType,
            Type handlerType,
            Func<IServiceProvider, IEnumerable<object?>> resolveHandlers,
            IMessageProcessor coreProcessor,
            IMessageProcessor? cachedPipeline)
        {
            EventType = eventType;
            HandlerType = handlerType;
            ResolveHandlers = resolveHandlers;
            CoreProcessor = coreProcessor;
            CachedPipeline = cachedPipeline;
            _createHandlerCache = CreateHandlerCache;
        }

        public Type EventType { get; }
        public Type HandlerType { get; }
        public Func<IServiceProvider, IEnumerable<object?>> ResolveHandlers { get; }
        public IMessageProcessor CoreProcessor { get; }
        public IMessageProcessor? CachedPipeline { get; }

        public ImmutableDictionary<string, object> GetMetadata(Type handlerConcreteType)
            => GetHandlerCache(handlerConcreteType).Metadata;

        public HandlerDispatchCache GetHandlerCache(Type handlerConcreteType)
        {
            var single = Volatile.Read(ref _singleHandlerCache);
            if (single is not null)
            {
                if (ReferenceEquals(single.HandlerType, handlerConcreteType))
                {
                    return single;
                }
            }
            else
            {
                var created = CreateHandlerCache(handlerConcreteType);
                var existing = Interlocked.CompareExchange(ref _singleHandlerCache, created, null);
                if (existing is null)
                {
                    return created;
                }

                if (ReferenceEquals(existing.HandlerType, handlerConcreteType))
                {
                    return existing;
                }
            }

            var map = Volatile.Read(ref _multiHandlerCache);
            if (map is null)
            {
                var created = new ConcurrentDictionary<Type, HandlerDispatchCache>();
                map = Interlocked.CompareExchange(ref _multiHandlerCache, created, null) ?? created;
            }

            return map.TryGetValue(handlerConcreteType, out var existingCache)
                ? existingCache
                : map.GetOrAdd(handlerConcreteType, _createHandlerCache);
        }

        private HandlerDispatchCache CreateHandlerCache(Type handlerConcreteType)
            => new(handlerConcreteType, CreateMetadataCore(EventType.Name, handlerConcreteType.Name));

        private static ImmutableDictionary<string, object> CreateMetadataCore(string eventTypeName, string handlerTypeName)
            => ImmutableDictionary.Create<string, object>()
                .Add("EventType", eventTypeName)
                .Add("HandlerType", handlerTypeName);

        internal sealed class HandlerDispatchCache
        {
            public HandlerDispatchCache(Type handlerType, ImmutableDictionary<string, object> metadata)
            {
                HandlerType = handlerType;
                Metadata = metadata;
                DefaultSuccessReceipt = new EventHandlerReceipt(handlerType, EventHandlerStatus.Succeeded, ProcessingResult.Successful());
                SingleSuccessReceiptList = Array.AsReadOnly([DefaultSuccessReceipt]);
            }

            public Type HandlerType { get; }
            public ImmutableDictionary<string, object> Metadata { get; }
            public EventHandlerReceipt DefaultSuccessReceipt { get; }
            public IReadOnlyList<EventHandlerReceipt> SingleSuccessReceiptList { get; }
        }
    }

    private sealed class BatchReceiptState : TaskCompletionSource<EventPublishReceipt>
    {
        private readonly Guid _messageId;
        private readonly EventHandlerReceipt[] _receipts;
        private int _remaining;

        public BatchReceiptState(Guid messageId, EventHandlerReceipt[] receipts, int initialRemaining)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _messageId = messageId;
            _receipts = receipts;
            _remaining = initialRemaining;
        }

        public void CompleteSlot(int index, EventHandlerReceipt receipt)
        {
            _receipts[index] = receipt;
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                TrySetResult(new EventPublishReceipt(_messageId, _receipts, takeOwnership: true));
            }
        }

        public void MarkAllScheduled()
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                TrySetResult(new EventPublishReceipt(_messageId, _receipts, takeOwnership: true));
            }
        }
    }

    /// <summary>
    /// Poolable envelope for event processing.
    /// </summary>
    private sealed class EventEnvelope
    {
        public IEvent Event { get; private set; } = null!;
        public object Handler { get; private set; } = null!;
        public EventTypeDispatch Dispatch { get; private set; } = null!;
        public CancellationToken CancellationToken { get; private set; }
        public TaskCompletionSource<ProcessingResult>? Completion { get; set; }
        public BatchReceiptState? BatchReceipt { get; set; }
        public int BatchIndex { get; set; }

        public void Initialize(IEvent @event, object handler, EventTypeDispatch dispatch, CancellationToken cancellationToken)
        {
            Event = @event;
            Handler = handler;
            Dispatch = dispatch;
            CancellationToken = cancellationToken;
        }

        public void Reset()
        {
            Event = null!;
            Handler = null!;
            Dispatch = null!;
            CancellationToken = default;
            Completion = null;
            BatchReceipt = null;
            BatchIndex = 0;
        }
    }

    /// <summary>
    /// Disposes the event bus by closing admission, cancelling pending admission waiters, and draining queued events.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        IsRunning = false;

        int newState;
        while (true)
        {
            var state = Volatile.Read(ref _writerState);
            if ((state & ClosedBit) != 0)
            {
                await _workersDrained.Task.ConfigureAwait(false);
                if (Volatile.Read(ref _faultException) is { } existingFault)
                {
                    ExceptionDispatchInfo.Capture(existingFault).Throw();
                }

                return;
            }

            newState = state | ClosedBit;
            if (Interlocked.CompareExchange(ref _writerState, newState, state) == state)
            {
                break;
            }
        }

        RejectAllWaiters();

        if (newState == ClosedBit)
        {
            OnWritersDrained();
        }

        await _workersDrained.Task.ConfigureAwait(false);
        if (Volatile.Read(ref _faultException) is { } fault)
        {
            ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }
}
