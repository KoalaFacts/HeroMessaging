using HeroMessaging.Utilities;
using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Observability;
using HeroMessaging.Abstractions.Transport;

namespace HeroMessaging.Transport.InMemory;

/// <summary>
/// In-memory message transport implementation for testing and development
/// High-performance implementation using System.Threading.Channels
/// </summary>
public class InMemoryTransport(
    InMemoryTransportOptions options,
    TimeProvider timeProvider,
    ITransportInstrumentation? instrumentation = null) : IMessageTransport
{
    private static readonly Random SharedRandom = CompatibilityHelpers.SharedRandom();

    // Helper to get Random instance
    private static Random GetRandom() => SharedRandom;

    private readonly InMemoryTransportOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly ITransportInstrumentation _instrumentation = instrumentation ?? NoOpTransportInstrumentation.Instance;
    private readonly bool _hasInstrumentation = instrumentation is not null && instrumentation is not NoOpTransportInstrumentation;
    private readonly ConcurrentDictionary<string, InMemoryQueue> _queues = new();
    private readonly ConcurrentDictionary<string, InMemoryTopic> _topics = new();
    private readonly ConcurrentDictionary<string, InMemoryConsumer> _consumers = new();
#if NET9_0_OR_GREATER
    private readonly Lock _stateLock = new();
#else
    private readonly object _stateLock = new();
#endif
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <inheritdoc/>
    public string Name => _options.Name;

    /// <inheritdoc/>
    public TransportState State { get; private set; } = TransportState.Disconnected;

    /// <inheritdoc/>
    public event EventHandler<TransportStateChangedEventArgs>? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<TransportErrorEventArgs>? Error;

    /// <inheritdoc/>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (State == TransportState.Connected)
                return;

            // Simulate network delay if configured
            if (_options.SimulateNetworkDelay)
            {
                ChangeState(TransportState.Connecting, "Connecting to in-memory transport");
                await CompatibilityHelpers.DelayAsync(_options.SimulatedDelayMin, _timeProvider, cancellationToken);
                ChangeState(TransportState.Connected, "Connected to in-memory transport");
            }
            else
            {
                // For in-memory transport, skip intermediate Connecting state since connection is instant
                ChangeState(TransportState.Connected, "Connected to in-memory transport");
            }
        }
        catch (Exception ex)
        {
            RaiseError(new TransportErrorEventArgs(ex, "ConnectAsync failed"));
            throw;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void RaiseError(TransportErrorEventArgs args)
    {
        Error?.Invoke(this, args);
    }

    /// <inheritdoc/>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        ChangeState(TransportState.Disconnecting, "Disconnecting from in-memory transport");

        // Stop all consumers and AWAIT their completion
        var stopTasks = _consumers.Values.Select(c => c.StopAsync(cancellationToken)).ToList();
        await Task.WhenAll(stopTasks);

        // Dispose all queues to stop background processing - use async disposal
        var disposeTasks = _queues.Values.Select(q => q.DisposeAsync().AsTask()).ToList();
        await Task.WhenAll(disposeTasks);

        _consumers.Clear();
        _queues.Clear();
        _topics.Clear();

        ChangeState(TransportState.Disconnected, "Disconnected from in-memory transport");
    }

    /// <inheritdoc/>
    public Task SendAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        if (!_hasInstrumentation && !_options.SimulateNetworkDelay)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            if (!_queues.TryGetValue(destination.Name, out var fastQueue))
            {
                fastQueue = _queues.GetOrAdd(destination.Name, name => new InMemoryQueue(name, _options.MaxQueueLength, _options.DropWhenFull));
            }

            return fastQueue.TryEnqueueSync(envelope)
                ? Task.CompletedTask
                : SendFastSlowAsync(fastQueue, destination.Name, envelope, cancellationToken);
        }

        return SendInstrumentedAsync(destination, envelope, cancellationToken);
    }

    private async Task SendFastSlowAsync(InMemoryQueue queue, string destinationName, TransportEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!await queue.EnqueueAsync(envelope, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Queue '{destinationName}' is full and DropWhenFull is false");
        }
    }

    private async Task SendInstrumentedAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken)
    {
        // Start send activity for distributed tracing
        var activity = _instrumentation.StartSendActivity(envelope, destination.Name, Name);
        var startTime = _timeProvider.GetTimestamp();

        try
        {
            // Inject trace context into envelope headers
            envelope = _instrumentation.InjectTraceContext(envelope, activity);

            _instrumentation.AddEvent(activity, "send.start");

            // Simulate network delay if configured
            if (_options.SimulateNetworkDelay)
            {
                var delay = GetRandom().Next(
                    (int)_options.SimulatedDelayMin.TotalMilliseconds,
                    (int)_options.SimulatedDelayMax.TotalMilliseconds);
                await CompatibilityHelpers.DelayAsync(TimeSpan.FromMilliseconds(delay), _timeProvider, cancellationToken);
            }

            if (!_queues.TryGetValue(destination.Name, out var queue))
            {
                queue = _queues.GetOrAdd(destination.Name, name => new InMemoryQueue(name, _options.MaxQueueLength, _options.DropWhenFull));
            }

            if (!await queue.EnqueueAsync(envelope, cancellationToken))
            {
                _instrumentation.RecordOperation(Name, "send", "failure");
                throw new InvalidOperationException($"Queue '{destination.Name}' is full and DropWhenFull is false");
            }

            _instrumentation.AddEvent(activity, "send.complete");

            // Record successful operation
            var durationMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _instrumentation.RecordSendDuration(Name, destination.Name, envelope.MessageType, durationMs);
            _instrumentation.RecordOperation(Name, "send", "success");
        }
        finally
        {
            // Always dispose the activity to prevent resource leaks
            activity?.Dispose();
        }
    }

    /// <inheritdoc/>
    public Task PublishAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        if (!_hasInstrumentation && !_options.SimulateNetworkDelay)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            if (!_topics.TryGetValue(topic.Name, out var fastTopic))
            {
                fastTopic = _topics.GetOrAdd(topic.Name, static name => new InMemoryTopic(name));
            }

            return fastTopic.PublishAsync(envelope, cancellationToken);
        }

        return PublishInstrumentedAsync(topic, envelope, cancellationToken);
    }

    private async Task PublishInstrumentedAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken)
    {
        // Start publish activity for distributed tracing
        var activity = _instrumentation.StartPublishActivity(envelope, topic.Name, Name);
        var startTime = _timeProvider.GetTimestamp();

        try
        {
            // Inject trace context into envelope headers
            envelope = _instrumentation.InjectTraceContext(envelope, activity);

            _instrumentation.AddEvent(activity, "publish.start");

            // Simulate network delay if configured
            if (_options.SimulateNetworkDelay)
            {
                var delay = GetRandom().Next(
                    (int)_options.SimulatedDelayMin.TotalMilliseconds,
                    (int)_options.SimulatedDelayMax.TotalMilliseconds);
                await CompatibilityHelpers.DelayAsync(TimeSpan.FromMilliseconds(delay), _timeProvider, cancellationToken);
            }

            if (!_topics.TryGetValue(topic.Name, out var inMemoryTopic))
            {
                inMemoryTopic = _topics.GetOrAdd(topic.Name, static name => new InMemoryTopic(name));
            }

            await inMemoryTopic.PublishAsync(envelope, cancellationToken);

            _instrumentation.AddEvent(activity, "publish.complete");

            // Record successful operation
            var durationMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _instrumentation.RecordSendDuration(Name, topic.Name, envelope.MessageType, durationMs);
            _instrumentation.RecordOperation(Name, "publish", "success");
        }
        finally
        {
            // Always dispose the activity to prevent resource leaks
            activity?.Dispose();
        }
    }

    /// <inheritdoc/>
    public async Task<ITransportConsumer> SubscribeAsync(
        TransportAddress source,
        Func<TransportEnvelope, MessageContext, CancellationToken, Task> handler,
        ConsumerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        options ??= ConsumerOptions.Default;

        var consumerId = options.ConsumerId ?? Guid.NewGuid().ToString();
        var consumer = new InMemoryConsumer(
            consumerId,
            source,
            handler,
            options,
            this,
            _timeProvider,
            _instrumentation);

        if (!_consumers.TryAdd(consumerId, consumer))
        {
            throw new InvalidOperationException($"Consumer '{consumerId}' already exists");
        }

        // Subscribe to queue or topic
        if (source.Type == TransportAddressType.Queue)
        {
            var queue = _queues.GetOrAdd(source.Name, name => new InMemoryQueue(name, _options.MaxQueueLength, _options.DropWhenFull));
            queue.AddConsumer(consumer);
        }
        else if (source.Type == TransportAddressType.Topic)
        {
            var topic = _topics.GetOrAdd(source.Name, name => new InMemoryTopic(name));
            topic.AddSubscription(consumer);
        }

        if (options.StartImmediately)
        {
            await consumer.StartAsync(cancellationToken);
        }

        return consumer;
    }

    /// <inheritdoc/>
    public Task ConfigureTopologyAsync(TransportTopology topology, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        // Create queues
        foreach (var queueDef in topology.Queues)
        {
            _queues.GetOrAdd(queueDef.Name, name => new InMemoryQueue(name, _options.MaxQueueLength, _options.DropWhenFull));
        }

        // Create topics
        foreach (var topicDef in topology.Topics)
        {
            _topics.GetOrAdd(topicDef.Name, name => new InMemoryTopic(name));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<TransportHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var health = new TransportHealth
        {
            TransportName = Name,
            Status = State == TransportState.Connected ? HealthStatus.Healthy : HealthStatus.Unhealthy,
            State = State,
            StatusMessage = State == TransportState.Connected ? "In-memory transport is healthy" : $"Transport state: {State}",
            Timestamp = _timeProvider.GetUtcNow(),
            Duration = TimeSpan.Zero,
            ActiveConnections = 1,
            ActiveConsumers = _consumers.Count,
            PendingMessages = _queues.Values.Sum(q => q.Depth) + _topics.Values.Sum(t => t.PendingMessages),
            Data = new Dictionary<string, object>
            {
                ["QueueCount"] = _queues.Count,
                ["TopicCount"] = _topics.Count,
                ["ConsumerCount"] = _consumers.Count
            }
        };

        return Task.FromResult(health);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _connectLock.Dispose();
    }

    internal void RemoveConsumer(string consumerId)
    {
        if (_consumers.TryRemove(consumerId, out var consumer))
            NotifyConsumerStopped(consumer);
    }

    internal void NotifyConsumerStopped(InMemoryConsumer consumer)
    {
        _consumers.TryRemove(consumer.ConsumerId, out _);

        if (consumer.Source.Type == TransportAddressType.Queue &&
            _queues.TryGetValue(consumer.Source.Name, out var queue))
        {
            queue.RemoveConsumer(consumer);
        }
        else if (consumer.Source.Type == TransportAddressType.Topic &&
            _topics.TryGetValue(consumer.Source.Name, out var topic))
        {
            topic.RemoveSubscription(consumer);
        }
    }

    internal void NotifyConsumerStarted(InMemoryConsumer consumer)
    {
        if (consumer.Source.Type == TransportAddressType.Queue &&
            _consumers.ContainsKey(consumer.ConsumerId) &&
            _queues.TryGetValue(consumer.Source.Name, out var queue))
        {
            queue.StartProcessingIfNeeded();
            queue.NotifyConsumerStarted();
        }
    }

    private void EnsureConnected()
    {
        if (State != TransportState.Connected)
        {
            throw new InvalidOperationException($"Transport is not connected. Current state: {State}");
        }
    }

    private void ChangeState(TransportState newState, string? reason = null)
    {
        TransportState oldState;
        lock (_stateLock)
        {
            oldState = State;
            State = newState;
        }

        if (oldState != newState)
        {
            StateChanged?.Invoke(this, new TransportStateChangedEventArgs(oldState, newState, reason));
        }
    }
}
