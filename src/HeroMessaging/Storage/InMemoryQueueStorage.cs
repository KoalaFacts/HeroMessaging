using System.Collections.Concurrent;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Storage;

/// <summary>
/// Represents the in memory queue storage type.
/// </summary>
public class InMemoryQueueStorage : IQueueStorage
{
    private static readonly Task<QueueEntry?> NullEntryTask = Task.FromResult<QueueEntry?>(null);
    private static readonly Task<IEnumerable<QueueEntry>> EmptyEntriesTask = Task.FromResult<IEnumerable<QueueEntry>>(Array.Empty<QueueEntry>());
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);

    private readonly ConcurrentDictionary<string, Queue> _queues = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Represents dequeue lock.
    /// </summary>
#if NET9_0_OR_GREATER
    private readonly Lock _dequeueLock = new();
#else
    private readonly object _dequeueLock = new();
#endif

    /// <summary>
    /// Initializes a new instance of the queue storage.
    /// </summary>
    public InMemoryQueueStorage(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Executes enqueue async.
    /// </summary>
    public Task<QueueEntry> EnqueueAsync(string queueName, IMessage message, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        var queue = _queues.GetOrAdd(queueName, _ => new Queue());
        var now = _timeProvider.GetUtcNow();

        var entry = new QueueEntry
        {
            Id = Guid.NewGuid().ToString(),
            Message = message,
            Options = options ?? new EnqueueOptions(),
            EnqueuedAt = now,
            VisibleAt = options?.Delay.HasValue == true
                ? now.Add(options.Delay.Value)
                : now
        };

        queue.Entries[entry.Id] = entry;
        return Task.FromResult(entry);
    }

    /// <summary>
    /// Executes dequeue async.
    /// </summary>
    public Task<QueueEntry?> DequeueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        if (!_queues.TryGetValue(queueName, out var queue))
        {
            return NullEntryTask;
        }

        lock (_dequeueLock)
        {
            if (queue.Entries.IsEmpty)
            {
                return NullEntryTask;
            }

            var now = _timeProvider.GetUtcNow();
            var maxDequeueCount = queue.Options?.MaxDequeueCount ?? 10;
            QueueEntry? best = null;

            foreach (var kvp in queue.Entries)
            {
                var candidate = kvp.Value;
                if (candidate.VisibleAt > now || candidate.DequeueCount >= maxDequeueCount)
                {
                    continue;
                }

                if (best is null ||
                    candidate.Options.Priority > best.Options.Priority ||
                    (candidate.Options.Priority == best.Options.Priority && candidate.EnqueuedAt < best.EnqueuedAt))
                {
                    best = candidate;
                }
            }

            if (best is not null)
            {
                best.DequeueCount++;
                best.VisibleAt = now.Add(queue.Options?.VisibilityTimeout ?? TimeSpan.FromMinutes(1));
                return Task.FromResult<QueueEntry?>(best);
            }

            return NullEntryTask;
        }
    }

    /// <summary>
    /// Executes peek async.
    /// </summary>
    public Task<IEnumerable<QueueEntry>> PeekAsync(string queueName, int count = 1, CancellationToken cancellationToken = default)
    {
        if (count <= 0 || !_queues.TryGetValue(queueName, out var queue) || queue.Entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        var now = _timeProvider.GetUtcNow();
        List<QueueEntry>? matches = null;

        foreach (var kvp in queue.Entries)
        {
            var entry = kvp.Value;
            if (entry.VisibleAt <= now)
            {
                (matches ??= []).Add(entry);
            }
        }

        if (matches is null)
        {
            return EmptyEntriesTask;
        }

        if (matches.Count > 1)
        {
            matches.Sort(static (left, right) =>
            {
                var byPriority = right.Options.Priority.CompareTo(left.Options.Priority);
                return byPriority != 0 ? byPriority : left.EnqueuedAt.CompareTo(right.EnqueuedAt);
            });
        }

        if (matches.Count > count)
        {
            matches.RemoveRange(count, matches.Count - count);
        }

        return Task.FromResult<IEnumerable<QueueEntry>>(matches);
    }

    /// <summary>
    /// Executes acknowledge async.
    /// </summary>
    public Task<bool> AcknowledgeAsync(string queueName, string entryId, CancellationToken cancellationToken = default)
    {
        if (_queues.TryGetValue(queueName, out var queue))
        {
            return Task.FromResult(queue.Entries.TryRemove(entryId, out _));
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// Executes reject async.
    /// </summary>
    public Task<bool> RejectAsync(string queueName, string entryId, bool requeue = false, CancellationToken cancellationToken = default)
    {
        if (_queues.TryGetValue(queueName, out var queue))
        {
            if (queue.Entries.TryGetValue(entryId, out var entry))
            {
                if (requeue)
                {
                    entry.VisibleAt = _timeProvider.GetUtcNow();
                    entry.DequeueCount = 0;
                    return Task.FromResult(true);
                }
                else
                {
                    return Task.FromResult(queue.Entries.TryRemove(entryId, out _));
                }
            }
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// Executes get queue depth async.
    /// </summary>
    public Task<long> GetQueueDepthAsync(string queueName, CancellationToken cancellationToken = default)
    {
        if (!_queues.TryGetValue(queueName, out var queue) || queue.Entries.IsEmpty)
        {
            return ZeroTask;
        }

        var now = _timeProvider.GetUtcNow();
        long count = 0;
        foreach (var kvp in queue.Entries)
        {
            if (kvp.Value.VisibleAt <= now)
            {
                count++;
            }
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }

    /// <summary>
    /// Executes create queue async.
    /// </summary>
    public Task<bool> CreateQueueAsync(string queueName, QueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        var queue = new Queue { Options = options };
        return Task.FromResult(_queues.TryAdd(queueName, queue));
    }

    /// <summary>
    /// Executes delete queue async.
    /// </summary>
    public Task<bool> DeleteQueueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_queues.TryRemove(queueName, out _));
    }

    /// <summary>
    /// Executes get queues async.
    /// </summary>
    public Task<IEnumerable<string>> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_queues.Keys.AsEnumerable());
    }

    /// <summary>
    /// Executes queue exists async.
    /// </summary>
    public Task<bool> QueueExistsAsync(string queueName, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_queues.ContainsKey(queueName));
    }

    private class Queue
    {
        public ConcurrentDictionary<string, QueueEntry> Entries { get; } = new();
        public QueueOptions? Options { get; set; }
    }
}
