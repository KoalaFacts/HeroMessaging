using HeroMessaging.Abstractions.Observability;
using HeroMessaging.Abstractions.Transport;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;

namespace HeroMessaging.Transport.RabbitMQ;

internal interface IRabbitMqConsumerHost
{
    string Name { get; }

    /// <summary>
    /// Publishes a failed message to <paramref name="sourceQueue"/>'s error queue and waits for the broker's
    /// confirmation. Returns <see langword="false"/> when no error queue is configured or the copy was not confirmed.
    /// </summary>
    Task<bool> TryMoveToErrorQueueAsync(string sourceQueue, BasicProperties properties, ReadOnlyMemory<byte> body);

    void RemoveConsumer(RabbitMqConsumer consumer);
}

/// <summary>
/// RabbitMQ implementation of ITransportConsumer
/// </summary>
internal sealed class RabbitMqConsumer : ITransportConsumer
{
    private readonly IChannel _channel;
    private readonly Func<TransportEnvelope, MessageContext, CancellationToken, Task> _handler;
    private readonly ConsumerOptions _options;
    private readonly IRabbitMqConsumerHost _transport;
    private readonly ILogger<RabbitMqConsumer> _logger;
    private readonly ITransportInstrumentation _instrumentation;
    private readonly TimeProvider _timeProvider;
    private readonly Action<IChannel>? _retireOwnedChannel;
    private AsyncEventingBasicConsumer? _consumer;
    private string? _consumerTag;
    private long _messagesProcessed;
    private long _messagesFailed;
    private long _messagesDeadLettered;
    private readonly ConsumerRetryAttempts _retryAttempts = new();
    private int _inFlightDeliveries;
    private TaskCompletionSource<bool>? _deliveriesDrained;
    private TaskCompletionSource<bool>? _consumerUnregistered;
    private TaskCompletionSource<bool>? _startCompleted;
    private TaskCompletionSource<bool> _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _stopTask;
    private Task? _disposeTask;
    private readonly AsyncLocal<DeliveryScope?> _currentDelivery = new();
#if NET9_0_OR_GREATER
    private readonly Lock _stateLock = new();
#else
    private readonly object _stateLock = new();
#endif

    /// <inheritdoc/>
    public string ConsumerId { get; }

    /// <inheritdoc/>
    public TransportAddress Source { get; }

    /// <inheritdoc/>
    public bool IsActive { get; private set; }

    public RabbitMqConsumer(
        string consumerId,
        TransportAddress source,
        IChannel channel,
        Func<TransportEnvelope, MessageContext, CancellationToken, Task> handler,
        ConsumerOptions options,
        IRabbitMqConsumerHost transport,
        ILogger<RabbitMqConsumer> logger,
        TimeProvider timeProvider,
        ITransportInstrumentation? instrumentation = null,
        Action<IChannel>? retireOwnedChannel = null)
    {
        ConsumerId = string.IsNullOrEmpty(consumerId)
            ? throw new ArgumentNullException(nameof(consumerId))
            : consumerId;
        if (string.IsNullOrEmpty(source.Name))
            throw new ArgumentException("Source address name cannot be null or empty", nameof(source));
        Source = source;
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _instrumentation = instrumentation ?? NoOpTransportInstrumentation.Instance;
        _retireOwnedChannel = retireOwnedChannel;
    }

    /// <summary>
    /// Start consuming messages
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (IsActive)
            {
                _logger.LogWarning("Consumer {ConsumerId} is already active", ConsumerId);
                return;
            }
            if (_stopTask is { IsCompleted: false })
                throw new InvalidOperationException($"Consumer {ConsumerId} is still stopping");

            _logger.LogInformation("Starting consumer {ConsumerId} for {Source}", ConsumerId, Source.Name);
            _stopTask = null;
            _consumerUnregistered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _startCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IsActive = true;
        }

        try
        {
            _consumer = new AsyncEventingBasicConsumer(_channel);
            _consumer.ReceivedAsync += OnMessageReceivedAsync;
            _consumer.RegisteredAsync += OnConsumerRegisteredAsync;
            _consumer.UnregisteredAsync += OnConsumerUnregisteredAsync;
            _consumer.ShutdownAsync += OnConsumerShutdownAsync;

            var configuredPrefetch = _options.PrefetchCount == 0 ? ushort.MaxValue : _options.PrefetchCount;
            var prefetchCount = (ushort)Math.Min(configuredPrefetch,
                RabbitMqCompat.Clamp(_options.ConcurrentMessageLimit, 1, ushort.MaxValue));
            await _channel.BasicQosAsync(
                prefetchSize: 0,
                prefetchCount: prefetchCount,
                global: false,
                cancellationToken).ConfigureAwait(false);

            _consumerTag = await _channel.BasicConsumeAsync(
                queue: Source.Name,
                autoAck: false, // Manual acknowledgment for reliability
                consumer: _consumer,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Consumer {ConsumerId} started with tag {ConsumerTag}", ConsumerId, _consumerTag);
        }
        catch
        {
            // BasicQos/BasicConsume may fail after registration was attempted.
            // Coordinate cleanup with StopCoreAsync rather than detaching
            // callbacks while a delivery may still be draining.
            _ = BeginStop();
            throw;
        }
        finally
        {
            _startCompleted.TrySetResult(true);
        }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        var stopTask = BeginStop();
        // The current callback cannot drain until its own StopAsync call returns.
        if (IsInCurrentDelivery)
            return Task.CompletedTask;
        return RabbitMqCompat.WaitAsync(stopTask, cancellationToken);
    }

    internal bool IsInCurrentDelivery => _currentDelivery.Value is { } delivery && Volatile.Read(ref delivery.Active);

    internal Task StopAndDrainAsync() => BeginStop();

    private Task BeginStop()
    {
        lock (_stateLock)
        {
            if (_stopTask is null)
            {
                if (!IsActive && _consumer is null)
                    return Task.CompletedTask;

                IsActive = false;
                _stopTask = Task.Run(StopCoreAsync);
            }
            return _stopTask;
        }
    }

    private async Task StopCoreAsync()
    {
        _logger.LogInformation("Stopping consumer {ConsumerId}", ConsumerId);
        if (_startCompleted is not null)
            await _startCompleted.Task.ConfigureAwait(false);

        try
        {
            if (_consumerTag is { Length: > 0 } consumerTag && _channel.IsOpen)
            {
                await _channel.BasicCancelAsync(consumerTag).ConfigureAwait(false);
                Task? unregistered;
                lock (_stateLock)
                    unregistered = _consumerUnregistered?.Task;
                if (unregistered is not null)
                    await unregistered.ConfigureAwait(false);
            }
        }
        finally
        {
            _stopRequested.TrySetResult(true);
        }

        Task? deliveriesDrained;
        lock (_stateLock)
            deliveriesDrained = _deliveriesDrained?.Task;
        if (deliveriesDrained is not null)
            await deliveriesDrained.ConfigureAwait(false);

        if (_consumer is not null)
        {
            _consumer.ReceivedAsync -= OnMessageReceivedAsync;
            _consumer.RegisteredAsync -= OnConsumerRegisteredAsync;
            _consumer.UnregisteredAsync -= OnConsumerUnregisteredAsync;
            _consumer.ShutdownAsync -= OnConsumerShutdownAsync;
            _consumer = null;
        }
        _consumerTag = null;

        _logger.LogInformation("Consumer {ConsumerId} stopped. Processed: {Processed}, Failed: {Failed}",
            ConsumerId, _messagesProcessed, _messagesFailed);
    }

    /// <inheritdoc/>
    public ConsumerMetrics GetMetrics()
    {
        return new ConsumerMetrics
        {
            MessagesProcessed = _messagesProcessed,
            MessagesFailed = _messagesFailed,
            MessagesDeadLettered = Interlocked.Read(ref _messagesDeadLettered),
            AverageProcessingDuration = TimeSpan.Zero // Could track with stopwatch
        };
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_stateLock)
        {
            _disposeTask ??= Task.Run(DisposeCoreAsync);
            disposeTask = _disposeTask;
        }

        // Defer closing the channel until this callback has settled its delivery.
        return IsInCurrentDelivery
            ? RabbitMqCompat.CompletedValueTask
            : new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await BeginStop().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (_channel.IsOpen)
                    await _channel.CloseAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogWarning(ex, "Error disposing channel for consumer {ConsumerId}", ConsumerId);
            }
            catch (AlreadyClosedException ex)
            {
                _logger.LogWarning(ex, "Error disposing channel for consumer {ConsumerId}", ConsumerId);
            }
            finally
            {
                try
                {
                    _channel.Dispose();
                }
                finally
                {
                    try
                    {
                        // Even if broker shutdown callbacks lag (or disposal
                        // throws), the consumer must retire its borrowed lease.
                        _retireOwnedChannel?.Invoke(_channel);
                    }
                    finally
                    {
                        _transport.RemoveConsumer(this);
                    }
                }
            }
        }

        _logger.LogDebug("Consumer {ConsumerId} disposed", ConsumerId);
    }

    private async Task OnMessageReceivedAsync(object sender, BasicDeliverEventArgs ea)
    {
        var previousDelivery = _currentDelivery.Value;
        var delivery = new DeliveryScope();
        var deferStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stopRequested;
        _currentDelivery.Value = delivery;
        lock (_stateLock)
        {
            stopRequested = _stopRequested.Task;
            if (_inFlightDeliveries++ == 0)
                _deliveriesDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var detached = false;
        try
        {
            var processing = ProcessMessageAsync(ea, stopRequested, deferStarted);
            if (await Task.WhenAny(processing, deferStarted.Task).ConfigureAwait(false) == deferStarted.Task
                && !processing.IsCompleted)
            {
                _ = CompleteDeferredDeliveryAsync(processing, delivery);
                detached = true;
                return;
            }

            await processing.ConfigureAwait(false);
        }
        finally
        {
            _currentDelivery.Value = previousDelivery;
            if (!detached)
                CompleteDelivery(delivery);
        }
    }

    private async Task CompleteDeferredDeliveryAsync(Task processing, DeliveryScope delivery)
    {
        var completed = await Task.WhenAny(processing).ConfigureAwait(false);
        try
        {
            if (completed.Exception is { } error)
                _logger.LogError(error, "Deferred delivery failed for consumer {ConsumerId}", ConsumerId);
        }
        finally
        {
            CompleteDelivery(delivery);
        }
    }

    private void CompleteDelivery(DeliveryScope delivery)
    {
        Volatile.Write(ref delivery.Active, false);
        lock (_stateLock)
        {
            if (--_inFlightDeliveries == 0)
            {
                _deliveriesDrained!.SetResult(true);
                _deliveriesDrained = null;
            }
        }
    }

    private async Task ProcessMessageAsync(BasicDeliverEventArgs ea, Task stopRequested, TaskCompletionSource<bool> deferStarted)
    {
        var messageId = ea.BasicProperties.MessageId ?? string.Empty;
        var dispositionStarted = 0;

        // chooseDisposition runs after this delivery is claimed, so work that decides the outcome (the error-queue copy)
        // happens at most once and is not repeated by the failure path when the caller's token is cancelled meanwhile.
        async Task SettleAsync(bool? requeue, CancellationToken cancellationToken, TimeSpan? delay = null,
            Func<Task<bool?>>? chooseDisposition = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (delay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delay));

            if (Interlocked.CompareExchange(ref dispositionStarted, 1, 0) != 0)
                throw new InvalidOperationException($"Message {messageId} has already been settled");

            var settled = false;
            try
            {
                if (chooseDisposition is not null)
                    requeue = await chooseDisposition().ConfigureAwait(false);

                if (delay is { } deferDelay && deferDelay > TimeSpan.Zero)
                {
                    deferStarted.TrySetResult(true);
                    await WaitForDeferDelayAsync(deferDelay, stopRequested, cancellationToken).ConfigureAwait(false);
                }

                // Once started, disposition must not be canceled midway through an uncertain broker write.
                if (requeue is bool shouldRequeue)
                    await _channel.BasicNackAsync(ea.DeliveryTag, multiple: false, shouldRequeue).ConfigureAwait(false);
                else
                    await _channel.BasicAckAsync(ea.DeliveryTag, multiple: false).ConfigureAwait(false);

                settled = true;
                if (delay > TimeSpan.Zero)
                    cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                // Closing the channel releases any unsettled delivery without risking a duplicate ack.
                if (!settled && _channel.IsOpen)
                {
                    try
                    {
                        await _channel.CloseAsync().ConfigureAwait(false);
                    }
                    catch (Exception closeError)
                    {
                        _logger.LogWarning(closeError, "Could not close channel after disposition failure for {MessageId}", messageId);
                    }
                }
            }
        }

        _logger.LogTrace("Received message {MessageId} from {Queue}", messageId, Source.Name);

        var startTime = _timeProvider.GetTimestamp();
        Activity? activity = null;
        var previousRetries = _retryAttempts.GetPreviousRetries(messageId, ea.BasicProperties.Headers);

        try
        {
            _instrumentation.AddEvent(activity, "receive.start");

            // Build transport envelope with headers including trace context
            var headers = ea.BasicProperties.Headers?
                .Where(static kvp => kvp.Value is not null)
                .ToImmutableDictionary(
                    static kvp => kvp.Key,
                    static kvp => kvp.Value!)
                ?? ImmutableDictionary<string, object>.Empty;

            var envelope = new TransportEnvelope
            {
                DeliveryCount = previousRetries ?? (ea.Redelivered ? 1 : 0),
                MessageId = messageId,
                CorrelationId = ea.BasicProperties.CorrelationId,
                ContentType = ea.BasicProperties.ContentType ?? "application/octet-stream",
                Body = ea.Body.ToArray(),
                MessageType = ea.BasicProperties.Type ?? "Unknown",
                Headers = headers
            };

            // Extract trace context from message headers
            var parentContext = _instrumentation.ExtractTraceContext(envelope);

            // Start receive activity with extracted parent context
            activity = _instrumentation.StartReceiveActivity(
                envelope,
                Source.Name,
                _transport.Name,
                ConsumerId,
                parentContext);

            _instrumentation.AddEvent(activity, "deserialization.start");

            // Build message context
            var context = new MessageContext
            {
                TransportName = _transport.Name,
                SourceAddress = Source,
                ReceiveTimestamp = _timeProvider.GetUtcNow(),
                Properties = new Dictionary<string, object>
                {
                    ["DeliveryTag"] = ea.DeliveryTag,
                    ["Redelivered"] = ea.Redelivered,
                    ["Exchange"] = ea.Exchange ?? string.Empty,
                    ["RoutingKey"] = ea.RoutingKey ?? string.Empty,
                    ["MessageId"] = envelope.MessageId,
                    ["CorrelationId"] = envelope.CorrelationId ?? string.Empty
                }.ToImmutableDictionary(),
                Acknowledge = async (ct) =>
                {
                    await SettleAsync(null, ct).ConfigureAwait(false);
                    _instrumentation.AddEvent(activity, "acknowledge");
                },
                Reject = async (requeue, ct) =>
                {
                    await SettleAsync(requeue, ct).ConfigureAwait(false);
                    _instrumentation.AddEvent(activity, requeue ? "reject.requeue" : "reject.drop");
                },
                Defer = async (delay, ct) =>
                {
                    await SettleAsync(true, ct, delay).ConfigureAwait(false);
                    _instrumentation.AddEvent(activity, "defer");
                },
                DeadLetter = async (reason, ct) =>
                {
                    await SettleAsync(false, ct,
                        chooseDisposition: () => MoveToErrorQueueOrRejectAsync(ea, previousRetries ?? 0, exception: null, reason))
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref _messagesDeadLettered);
                    _retryAttempts.Clear(messageId);
                    _instrumentation.AddEvent(activity, "deadletter",
                    [
                        new KeyValuePair<string, object?>("reason", reason ?? "unknown")
                    ]);
                }
            };

            _instrumentation.AddEvent(activity, "deserialization.complete");
            _instrumentation.AddEvent(activity, "handler.start");

            // Process message
            await _handler(envelope, context, CancellationToken.None).ConfigureAwait(false);

            _instrumentation.AddEvent(activity, "handler.complete");

            if (_options.AutoAcknowledge && Volatile.Read(ref dispositionStarted) == 0)
                await SettleAsync(null, CancellationToken.None).ConfigureAwait(false);

            Interlocked.Increment(ref _messagesProcessed);
            _retryAttempts.Clear(messageId);

            // Record successful operation
            var durationMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _instrumentation.RecordReceiveDuration(_transport.Name, Source.Name, envelope.MessageType, durationMs);
            _instrumentation.RecordOperation(_transport.Name, "receive", "success");

            _logger.LogTrace("Successfully processed message {MessageId}", messageId);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _messagesFailed);

            // Record error
            _instrumentation.RecordError(activity, ex);
            _instrumentation.RecordOperation(_transport.Name, "receive", "failure");

            _logger.LogError(ex, "Error processing message {MessageId} from {Queue}", messageId, Source.Name);

            if (Volatile.Read(ref dispositionStarted) == 0)
                await SettleFailureAsync((requeue, token, delay) => SettleAsync(requeue, token, delay), ea, previousRetries, ex).ConfigureAwait(false);
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>
    /// Applies <see cref="ConsumerOptions.MessageRetryPolicy"/> to a handler failure: requeue after the policy's
    /// backoff while retries remain, otherwise reject without requeue so a configured dead-letter exchange retains it.
    /// </summary>
    /// <param name="settle">Settles the delivery once (requeue flag, cancellation, delay).</param>
    /// <param name="ea">The failed delivery.</param>
    /// <param name="previousRetries">Known earlier retries, or <see langword="null"/> when they cannot be counted.</param>
    /// <param name="exception">The handler failure.</param>
    private async Task SettleFailureAsync(
        Func<bool?, CancellationToken, TimeSpan?, Task> settle,
        BasicDeliverEventArgs ea,
        int? previousRetries,
        Exception exception)
    {
        var messageId = ea.BasicProperties.MessageId ?? string.Empty;
        var redelivered = ea.Redelivered;
        var policy = _options.MessageRetryPolicy;
        var retries = previousRetries ?? (redelivered ? 1 : 0);
        if (_options.RequeueOnFailure)
        {
            // Without a message ID or broker count a redelivery cannot be counted: allow one retry, then reject,
            // so a finite policy can never loop forever.
            var untrackable = previousRetries is null && redelivered && policy.MaxAttempts != -1;
            var nextRetry = previousRetries is { } known && messageId.Length > 0
                ? _retryAttempts.Increment(messageId, known)
                : retries + 1;
            if (!untrackable && policy.ShouldRetry(nextRetry))
            {
                // Never let a misconfigured policy (for example a negative MaxDelay) leave the delivery unsettled.
                var delay = policy.CalculateDelay(nextRetry) is var calculated && calculated > TimeSpan.Zero ? calculated : TimeSpan.Zero;
                _logger.LogWarning(
                    "Retrying message {MessageId} from {Queue}: retry {Retry} of {MaxAttempts} after {Delay}",
                    messageId, Source.Name, nextRetry, policy.MaxAttempts == -1 ? "unlimited" : policy.MaxAttempts, delay);
                await settle(true, CancellationToken.None, delay).ConfigureAwait(false);
                return;
            }
        }

        _retryAttempts.Clear(messageId);
        var disposition = await MoveToErrorQueueOrRejectAsync(ea, retries, exception, reason: null).ConfigureAwait(false);
        if (disposition is not null)
        {
            _logger.LogError(
                "Rejecting message {MessageId} from {Queue} without requeue after {Retries} retries. RabbitMQ keeps it only if the queue has a dead-letter exchange (QueueDefinition.DeadLetterExchange) or RabbitMqTransportOptions.ErrorQueueSuffix names an existing error queue; raise ConsumerOptions.MessageRetryPolicy.MaxAttempts to retry longer",
                messageId, Source.Name, retries);
        }

        await settle(disposition, CancellationToken.None, null).ConfigureAwait(false);
        Interlocked.Increment(ref _messagesDeadLettered);
    }

    /// <summary>
    /// Publishes a copy with failure headers to the error queue (when configured) and returns the disposition for the
    /// original delivery: <see langword="null"/> (acknowledge) once the copy is confirmed, otherwise
    /// <see langword="false"/> (reject without requeue).
    /// </summary>
    private async Task<bool?> MoveToErrorQueueOrRejectAsync(BasicDeliverEventArgs ea, int retries, Exception? exception, string? reason)
    {
        var properties = new BasicProperties(ea.BasicProperties)
        {
            Headers = FaultHeaders.Create(ea.BasicProperties.Headers, Source.Name, ConsumerId, retries, _timeProvider.GetUtcNow(), exception, reason),
            // The broker rejects a copy whose user-id names another account than this connection's.
            UserId = null,
            // The original is acknowledged once the copy is confirmed, so the copy must not expire or be lost on a
            // broker restart (RabbitMQ also drops a message's expiration when it dead-letters it).
            Expiration = null,
            Persistent = true
        };
        try
        {
            if (await _transport.TryMoveToErrorQueueAsync(Source.Name, properties, ea.Body).ConfigureAwait(false))
            {
                _logger.LogWarning("Moved message {MessageId} from {Queue} to its error queue", ea.BasicProperties.MessageId, Source.Name);
                return null;
            }
        }
        catch (Exception moveError) when (moveError is not OutOfMemoryException)
        {
            _logger.LogWarning(moveError,
                "Could not move message {MessageId} from {Queue} to its error queue; rejecting it instead",
                ea.BasicProperties.MessageId, Source.Name);
        }

        return false;
    }

    private async Task WaitForDeferDelayAsync(TimeSpan delay, Task stopRequested, CancellationToken cancellationToken)
    {
        var remaining = delay;
        while (remaining > TimeSpan.Zero && !stopRequested.IsCompleted)
        {
            var segment = remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining;
            using var timerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timer = RabbitMqCompat.DelayAsync(segment, _timeProvider, timerCancellation.Token);
            if (await Task.WhenAny(timer, stopRequested).ConfigureAwait(false) == stopRequested)
            {
                await RabbitMqCompat.CancelAsync(timerCancellation).ConfigureAwait(false);
                return;
            }

            try
            {
                await timer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            remaining -= segment;
        }
    }

    private Task OnConsumerShutdownAsync(object? sender, ShutdownEventArgs e)
    {
        _logger.LogWarning(
            "Consumer {ConsumerId} shutdown: ReplyCode: {ReplyCode}, ReplyText: {ReplyText}",
            ConsumerId, e.ReplyCode, e.ReplyText);

        lock (_stateLock)
        {
            IsActive = false;
            _consumerUnregistered?.TrySetResult(true);
            _stopRequested.TrySetResult(true);
        }
        return Task.CompletedTask;
    }

    private Task OnConsumerUnregisteredAsync(object? sender, ConsumerEventArgs e)
    {
        lock (_stateLock)
        {
            IsActive = false;
            _consumerUnregistered?.TrySetResult(true);
            _stopRequested.TrySetResult(true);
        }
        return Task.CompletedTask;
    }

    private Task OnConsumerRegisteredAsync(object? sender, ConsumerEventArgs e)
    {
        lock (_stateLock)
        {
            if (_consumerUnregistered?.Task.IsCompleted == true)
                _consumerUnregistered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_stopTask is null)
            {
                if (_stopRequested.Task.IsCompleted)
                    _stopRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                IsActive = true;
            }
        }
        return Task.CompletedTask;
    }

    private sealed class DeliveryScope
    {
        public bool Active = true;
    }
}
