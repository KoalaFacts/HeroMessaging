using HeroMessaging.Utilities;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Tasks.Dataflow;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Metrics;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Idempotency;
using HeroMessaging.Processing.Decorators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Event bus implementation using the pipeline architecture.
/// Caches handler dispatch while preserving per-event decorator lifetimes.
/// </summary>
public class EventBus : IEventBus, IHandlerCancellableEventPublisher, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EventBus> _logger;
    private readonly ActionBlock<EventEnvelope> _processingBlock;
    private readonly MessageProcessingPipelineBuilder _pipelineBuilder;
    private readonly int _maxPooledEnvelopes;

    private readonly ConcurrentDictionary<Type, IMessageProcessor> _coreProcessors = new();
    private readonly ConcurrentDictionary<Type, IMessageProcessor> _cachedPipelines = new();
    private readonly bool _canCachePipelines;
    private readonly ConcurrentDictionary<(Type EventType, Type HandlerType), ImmutableDictionary<string, object>> _contextMetadata = new();

    // Lightweight object pool for EventEnvelope using ConcurrentBag (zero dependencies)
    private readonly ConcurrentBag<EventEnvelope> _envelopePool = [];
    private int _pooledEnvelopeCount;
    private const int DefaultTaskArraySize = 8; // Most events have <8 handlers

    // Lock-free metrics using Interlocked
    private long _publishedCount;
    private long _failedCount;
    private int _registeredHandlers;
    /// <summary>
    /// Initializes a new instance of the <see cref="EventBus"/> class.
    /// </summary>

    public EventBus(IServiceProvider serviceProvider, ILogger<EventBus>? logger = null)
        : this(serviceProvider, logger, null)
    {
    }

    /// <summary>
    /// Initializes a new instance with configurable in-process capacity limits.
    /// </summary>
    public EventBus(IServiceProvider serviceProvider, ILogger<EventBus>? logger = null, EventBusOptions? options = null)
    {
        var settings = EventBusSettings.Resolve(options ?? new EventBusOptions(), Environment.ProcessorCount);
        _serviceProvider = serviceProvider;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<EventBus>.Instance;
        _pipelineBuilder = new MessageProcessingPipelineBuilder(serviceProvider);
        _maxPooledEnvelopes = settings.MaxPooledEnvelopes;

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

        _processingBlock = new ActionBlock<EventEnvelope>(
            DispatchEventWithPipeline,
            new ExecutionDataflowBlockOptions
            {
                MaxDegreeOfParallelism = settings.MaxDegreeOfParallelism,
                BoundedCapacity = settings.BoundedCapacity
            });
    }
    /// <summary>
    /// Gets or sets is running.
    /// </summary>

    public bool IsRunning { get; private set; } = true;
    /// <summary>
    /// Executes configure pipeline.
    /// </summary>

    private void ConfigurePipeline()
    {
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
        // Use cached handler type - avoids MakeGenericType allocation after first call
        var handlerType = HandlerTypeCache.GetEventHandlerType(eventType);

        // Enumerate handlers directly without ToList() allocation
        var enumerator = _serviceProvider.GetServices(handlerType).GetEnumerator();
        var handlerCount = 0;
        var handedOff = false;
        try
        {
            while (enumerator.MoveNext())
            {
                var handler = enumerator.Current;
                if (handler is null) continue;

                // Get envelope from pool instead of allocating (if available)
                var envelope = RentEnvelope();
                envelope.Initialize(@event, handler, handlerType, cancellationToken);

                if (!_processingBlock.Post(envelope))
                {
                    handedOff = true;
                    return PublishBackpressureAsync(@event, handlerType, envelope, enumerator, handlerCount, cancellationToken);
                }

                handlerCount++;
            }

            if (handlerCount == 0)
            {
                _logger.LogDebug("No handlers found for event type {EventType}", eventType.Name);
                return Task.CompletedTask;
            }

            // Lock-free metrics update using Interlocked
            Interlocked.Increment(ref _publishedCount);
            Interlocked.Exchange(ref _registeredHandlers, handlerCount);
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

    private async Task PublishBackpressureAsync(
        IEvent @event,
        Type handlerType,
        EventEnvelope pendingEnvelope,
        IEnumerator<object?> enumerator,
        int postedCount,
        CancellationToken cancellationToken)
    {
        var taskCount = 0;
        var handlerCount = postedCount;
        Task<bool>[]? taskArray = null;
        try
        {
            taskArray = ArrayPool<Task<bool>>.Shared.Rent(DefaultTaskArraySize);
            taskArray[taskCount++] = _processingBlock.SendAsync(pendingEnvelope, cancellationToken);
            handlerCount++;

            while (enumerator.MoveNext())
            {
                var handler = enumerator.Current;
                if (handler is null) continue;

                if (taskCount >= taskArray.Length)
                {
                    var newArray = ArrayPool<Task<bool>>.Shared.Rent(taskArray.Length * 2);
                    Array.Copy(taskArray, newArray, taskCount);
                    ArrayPool<Task<bool>>.Shared.Return(taskArray, clearArray: true);
                    taskArray = newArray;
                }

                var envelope = RentEnvelope();
                envelope.Initialize(@event, handler, handlerType, cancellationToken);
                taskArray[taskCount++] = _processingBlock.SendAsync(envelope, cancellationToken);
                handlerCount++;
            }

            Interlocked.Increment(ref _publishedCount);
            Interlocked.Exchange(ref _registeredHandlers, handlerCount);

            for (var i = 0; i < taskCount; i++)
            {
                await taskArray[i].ConfigureAwait(false);
            }
        }
        finally
        {
            enumerator.Dispose();
            if (taskArray is not null)
            {
                ArrayPool<Task<bool>>.Shared.Return(taskArray, clearArray: true);
            }
        }
    }

    /// <inheritdoc />
    public Task<EventPublishReceipt> PublishAndWaitAsync(IEvent @event, CancellationToken cancellationToken = default)
        // The caller's token cancels waiting, not handler execution or pending admission.
        => PublishAndWaitCoreAsync(@event, CancellationToken.None, cancellationToken);

    /// <inheritdoc />
    Task<EventPublishReceipt> IHandlerCancellableEventPublisher.PublishAndWaitWithHandlerCancellationAsync(
        IEvent @event, CancellationToken cancellationToken)
        => PublishAndWaitCoreAsync(@event, cancellationToken, cancellationToken);

    private async Task<EventPublishReceipt> PublishAndWaitCoreAsync(IEvent @event, CancellationToken handlerToken,
        CancellationToken cancellationToken)
    {
        CompatibilityHelpers.ThrowIfNull(@event);
        cancellationToken.ThrowIfCancellationRequested();
        var messageId = @event.MessageId;
        var handlerType = HandlerTypeCache.GetEventHandlerType(@event.GetType());
        Task<EventHandlerReceipt>? firstDelivery = null;
        List<Task<EventHandlerReceipt>>? deliveries = null;
        var handlerCount = 0;

        foreach (var handler in _serviceProvider.GetServices(handlerType))
        {
            if (handler is null) continue;
            var completion = new TaskCompletionSource<ProcessingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var envelope = RentEnvelope();
            envelope.Initialize(@event, handler, handlerType, handlerToken);
            envelope.Completion = completion;
            var delivery = PublishTrackedHandlerAsync(envelope, handler.GetType(), completion);
            if (handlerCount == 0)
            {
                firstDelivery = delivery;
            }
            else
            {
                deliveries ??= [firstDelivery!];
                deliveries.Add(delivery);
            }

            handlerCount++;
        }

        if (handlerCount == 0)
        {
            return new EventPublishReceipt(messageId, []);
        }

        Interlocked.Increment(ref _publishedCount);
        Interlocked.Exchange(ref _registeredHandlers, handlerCount);

        if (deliveries is null)
        {
            var outcome = await firstDelivery!.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new EventPublishReceipt(messageId, [outcome]);
        }

        var outcomes = await Task.WhenAll(deliveries).WaitAsync(cancellationToken).ConfigureAwait(false);
        return new EventPublishReceipt(messageId, outcomes);
    }

    private async Task<EventHandlerReceipt> PublishTrackedHandlerAsync(EventEnvelope envelope, Type handlerType,
        TaskCompletionSource<ProcessingResult> completion)
    {
        bool accepted;
        try
        {
            accepted = await _processingBlock.SendAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReturnEnvelope(envelope);
            return new EventHandlerReceipt(handlerType, EventHandlerStatus.Rejected, ProcessingResult.Failed(ex));
        }

        if (!accepted)
        {
            ReturnEnvelope(envelope);
            return new EventHandlerReceipt(handlerType, EventHandlerStatus.Rejected);
        }

        // Faulted Dataflow blocks can discard queued deliveries without invoking their delegate.
        if (!completion.Task.IsCompleted)
            await Task.WhenAny(completion.Task, _processingBlock.Completion).ConfigureAwait(false);

        if (completion.Task.IsCompleted)
        {
            var result = await completion.Task.ConfigureAwait(false);
            return new EventHandlerReceipt(handlerType,
                result.Success ? EventHandlerStatus.Succeeded : EventHandlerStatus.Failed, result);
        }

        var failure = _processingBlock.Completion.Exception?.GetBaseException()
            ?? new InvalidOperationException("The event bus terminated before this handler delivery completed.");
        return new EventHandlerReceipt(handlerType, EventHandlerStatus.Aborted, ProcessingResult.Failed(failure));
    }

    private Task DispatchEventWithPipeline(EventEnvelope envelope)
        => envelope.Completion is { } completion
            ? ProcessTrackedEventWithPipeline(envelope, completion)
            : ProcessEventWithPipeline(envelope);

    private async Task ProcessTrackedEventWithPipeline(EventEnvelope envelope,
        TaskCompletionSource<ProcessingResult> completion)
    {
        try
        {
            await ProcessEventWithPipeline(envelope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The core returns its envelope to the pool, so retain the tracker separately.
            completion.TrySetResult(ProcessingResult.Failed(ex));
            throw;
        }
    }

    private IMessageProcessor GetCoreProcessor(Type eventType) =>
        _coreProcessors.GetOrAdd(eventType, static type =>
        {
            var invoker = EventHandlerInvokerCache.Get(type);
            return new CoreMessageProcessor((message, context, ct) =>
                new ValueTask(invoker(context.Handler!, (IEvent)message, ct)));
        });

    private Task ProcessEventWithPipeline(EventEnvelope envelope)
    {
        // EventBus handlers execute asynchronously in their own independent transaction context, never inside the
        // publisher's transaction; detach any IdempotencyCommitScope captured by ActionBlock's ExecutionContext.
        IdempotencyCommitScope.ClearAmbient();
        ValueTask<ProcessingResult> processTask;
        try
        {
            var eventType = envelope.Event.GetType();
            var pipeline = _canCachePipelines
                ? _cachedPipelines.GetOrAdd(eventType, type => _pipelineBuilder.Build(GetCoreProcessor(type)))
                : _pipelineBuilder.Build(GetCoreProcessor(eventType));

            // Create processing context (struct - stack allocated)
            var context = new ProcessingContext
            {
                Component = "EventBus",
                Handler = envelope.Handler,
                HandlerType = envelope.HandlerType,
                Metadata = _contextMetadata.GetOrAdd((eventType, envelope.Handler.GetType()),
                    static types => ImmutableDictionary<string, object>.Empty
                        .Add("EventType", types.EventType.Name)
                        .Add("HandlerType", types.HandlerType.Name))
            };

            // Process through the pipeline
            processTask = pipeline.ProcessAsync(envelope.Event, context, envelope.CancellationToken);
        }
        catch (Exception ex)
        {
            ReturnEnvelope(envelope);
            return Task.FromException(ex);
        }

        if (processTask.IsCompletedSuccessfully)
        {
            FinishEventWithPipeline(envelope, processTask.Result);
            return Task.CompletedTask;
        }

        return CompleteEventWithPipelineAsync(envelope, processTask);
    }

    private async Task CompleteEventWithPipelineAsync(EventEnvelope envelope, ValueTask<ProcessingResult> processTask)
    {
        ProcessingResult result;
        try
        {
            result = await processTask.ConfigureAwait(false);
        }
        catch
        {
            ReturnEnvelope(envelope);
            throw;
        }

        FinishEventWithPipeline(envelope, result);
    }

    private void FinishEventWithPipeline(EventEnvelope envelope, ProcessingResult result)
    {
        try
        {
            if (!result.Success && result.Exception != null)
            {
                // Lock-free failure count increment
                Interlocked.Increment(ref _failedCount);

                _logger.LogError(result.Exception,
                    "Failed to process event {EventType} with handler {HandlerType}: {Message}",
                    envelope.Event.GetType().Name,
                    envelope.Handler.GetType().Name,
                    result.Message);
            }

            envelope.Completion?.TrySetResult(result);
        }
        finally
        {
            // Return envelope to pool for reuse
            ReturnEnvelope(envelope);
        }
    }

    private EventEnvelope RentEnvelope()
    {
        if (!_envelopePool.TryTake(out var envelope))
            return new EventEnvelope();

        Interlocked.Decrement(ref _pooledEnvelopeCount);
        return envelope;
    }

    private void ReturnEnvelope(EventEnvelope envelope)
    {
        envelope.Reset();
        // Reserve capacity before publishing the envelope to concurrent renters.
        if (Interlocked.Increment(ref _pooledEnvelopeCount) <= _maxPooledEnvelopes)
            _envelopePool.Add(envelope);
        else
            Interlocked.Decrement(ref _pooledEnvelopeCount);
    }
    /// <summary>
    /// Executes get metrics.
    /// </summary>

    public IEventBusMetrics GetMetrics()
    {
        // Lock-free reads using Interlocked.Read for 64-bit values
        return new EventBusMetrics
        {
            PublishedCount = Interlocked.Read(ref _publishedCount),
            FailedCount = Interlocked.Read(ref _failedCount),
            RegisteredHandlers = Volatile.Read(ref _registeredHandlers)
        };
    }

    private class EventBusMetrics : IEventBusMetrics
    {
        public long PublishedCount { get; init; }
        public long FailedCount { get; init; }
        public int RegisteredHandlers { get; init; }
    }

    /// <summary>
    /// Poolable envelope for event processing.
    /// Supports Initialize/Reset pattern for ObjectPool reuse.
    /// </summary>
    private class EventEnvelope
    {
        public IEvent Event { get; private set; } = null!;
        public object Handler { get; private set; } = null!;
        public Type HandlerType { get; private set; } = null!;
        public CancellationToken CancellationToken { get; private set; }
        public TaskCompletionSource<ProcessingResult>? Completion { get; set; }

        public void Initialize(IEvent @event, object handler, Type handlerType, CancellationToken cancellationToken)
        {
            Event = @event;
            Handler = handler;
            HandlerType = handlerType;
            CancellationToken = cancellationToken;
        }

        public void Reset()
        {
            Event = null!;
            Handler = null!;
            HandlerType = null!;
            CancellationToken = default;
            Completion = null;
        }
    }

    /// <summary>
    /// Disposes the event bus by completing the processing block.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        IsRunning = false;
        _processingBlock.Complete();
        await _processingBlock.Completion.ConfigureAwait(false);
    }
}
