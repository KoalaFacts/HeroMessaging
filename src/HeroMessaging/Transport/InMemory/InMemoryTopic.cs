using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Transport;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Transport.InMemory;

/// <summary>
/// In-memory topic for pub/sub pattern.
/// Broadcasts messages to all subscribed consumers using a lock-free subscription snapshot.
/// </summary>
internal class InMemoryTopic
{
    private readonly ConcurrentDictionary<string, InMemoryConsumer> _subscriptions = new();
#if NET9_0_OR_GREATER
    private readonly Lock _snapshotLock = new();
#else
    private readonly object _snapshotLock = new();
#endif
    private InMemoryConsumer[] _subscriptionSnapshot = [];
    private readonly ILogger<InMemoryTopic>? _logger;
    private readonly string _topicName;
    private long _publishedCount;
    private long _pendingMessages;

    public InMemoryTopic(string topicName, ILogger<InMemoryTopic>? logger = null)
    {
        _topicName = topicName;
        _logger = logger;
    }

    public long PublishedCount => Interlocked.Read(ref _publishedCount);
    public long PendingMessages => Interlocked.Read(ref _pendingMessages);

    public Task PublishAsync(TransportEnvelope envelope, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _publishedCount);

        var snapshot = Volatile.Read(ref _subscriptionSnapshot);
        if (snapshot.Length == 0)
        {
            return Task.CompletedTask;
        }

        if (snapshot.Length == 1)
        {
            return DeliverToSubscriberAsync(snapshot[0], envelope, cancellationToken);
        }

        var tasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            tasks[i] = DeliverToSubscriberAsync(snapshot[i], envelope, cancellationToken);
        }

        return Task.WhenAll(tasks);
    }

    private Task DeliverToSubscriberAsync(InMemoryConsumer subscription, TransportEnvelope envelope, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pendingMessages);
        Task delivery;
        try
        {
            delivery = subscription.DeliverMessageAsync(envelope, cancellationToken);
        }
        catch (Exception ex)
        {
            // Log error but don't fail publishing
            // Individual consumer failures shouldn't affect other consumers
            _logger?.LogWarning(ex, "Failed to deliver message to consumer {ConsumerId} on topic {TopicName}", subscription.ConsumerId, _topicName);
            Interlocked.Decrement(ref _pendingMessages);
            return Task.CompletedTask;
        }

        if (delivery.Status == TaskStatus.RanToCompletion)
        {
            Interlocked.Decrement(ref _pendingMessages);
            return Task.CompletedTask;
        }

        return CompleteDeliveryToSubscriberAsync(subscription, delivery);
    }

    private async Task CompleteDeliveryToSubscriberAsync(InMemoryConsumer subscription, Task delivery)
    {
        try
        {
            await delivery.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Log error but don't fail publishing
            // Individual consumer failures shouldn't affect other consumers
            _logger?.LogWarning(ex, "Failed to deliver message to consumer {ConsumerId} on topic {TopicName}", subscription.ConsumerId, _topicName);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingMessages);
        }
    }

    public void AddSubscription(InMemoryConsumer consumer)
    {
        lock (_snapshotLock)
        {
            if (_subscriptions.TryAdd(consumer.ConsumerId, consumer))
            {
                Volatile.Write(ref _subscriptionSnapshot, [.. _subscriptions.Values]);
            }
        }
    }

    public void RemoveSubscription(InMemoryConsumer consumer)
    {
        lock (_snapshotLock)
        {
            if (_subscriptions.TryRemove(consumer.ConsumerId, out _))
            {
                Volatile.Write(ref _subscriptionSnapshot, [.. _subscriptions.Values]);
            }
        }
    }
}
