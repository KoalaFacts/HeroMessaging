using System.Collections.Concurrent;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Storage;
/// <summary>
/// Represents the in memory inbox storage type.
/// </summary>

public class InMemoryInboxStorage : IInboxStorage
{
    private static readonly Task<IEnumerable<InboxEntry>> EmptyEntriesTask = Task.FromResult<IEnumerable<InboxEntry>>(Array.Empty<InboxEntry>());
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);

    /// <summary>
    /// Represents entries.
    /// </summary>
    private readonly ConcurrentDictionary<string, InboxEntry> _entries = new();
    private readonly TimeProvider _timeProvider;
    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryInboxStorage"/> class.
    /// </summary>

    public InMemoryInboxStorage(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }
    /// <summary>
    /// Executes add async.
    /// </summary>

    public Task<InboxEntry?> AddAsync(IMessage message, InboxOptions options, CancellationToken cancellationToken = default)
    {
        var messageId = message.MessageId.ToString();

        var entry = new InboxEntry
        {
            Id = messageId,
            Message = message,
            Options = options,
            Status = InboxStatus.Pending,
            ReceivedAt = _timeProvider.GetUtcNow()
        };

        if (options.RequireIdempotency)
        {
            return Task.FromResult<InboxEntry?>(_entries.TryAdd(messageId, entry) ? entry : null);
        }

        _entries[messageId] = entry;
        return Task.FromResult<InboxEntry?>(entry);
    }
    /// <summary>
    /// Executes is duplicate async.
    /// </summary>

    public Task<bool> IsDuplicateAsync(string messageId, TimeSpan? window = null, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(messageId, out var entry))
        {
            if (window.HasValue)
            {
                // Entry is duplicate if received AFTER (not at) the cutoff time
                var cutoff = _timeProvider.GetUtcNow().Subtract(window.Value);
                return Task.FromResult(entry.ReceivedAt > cutoff);
            }

            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes get async.
    /// </summary>

    public Task<InboxEntry?> GetAsync(string messageId, CancellationToken cancellationToken = default)
    {
        _entries.TryGetValue(messageId, out var entry);
        return Task.FromResult<InboxEntry?>(entry);
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public Task<bool> MarkProcessedAsync(string messageId, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(messageId, out var entry))
        {
            entry.Status = InboxStatus.Processed;
            entry.ProcessedAt = _timeProvider.GetUtcNow();
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public Task<bool> MarkFailedAsync(string messageId, string error, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(messageId, out var entry))
        {
            entry.Status = InboxStatus.Failed;
            entry.Error = error;
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public Task<IEnumerable<InboxEntry>> GetPendingAsync(InboxQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Limit <= 0 || _entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        var status = query.Status.HasValue
            ? query.Status.Value switch
            {
                InboxStatus.Pending => InboxStatus.Pending,
                InboxStatus.Processing => InboxStatus.Processing,
                InboxStatus.Processed => InboxStatus.Processed,
                InboxStatus.Failed => InboxStatus.Failed,
                InboxStatus.Duplicate => InboxStatus.Duplicate,
                _ => InboxStatus.Pending
            }
            : InboxStatus.Pending;

        List<InboxEntry>? matches = null;
        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.Status != status)
            {
                continue;
            }

            if (query.OlderThan.HasValue && entry.ReceivedAt >= query.OlderThan.Value)
            {
                continue;
            }

            if (query.NewerThan.HasValue && entry.ReceivedAt <= query.NewerThan.Value)
            {
                continue;
            }

            (matches ??= []).Add(entry);
        }

        if (matches is null)
        {
            return EmptyEntriesTask;
        }

        if (matches.Count > 1)
        {
            matches.Sort(static (left, right) => left.ReceivedAt.CompareTo(right.ReceivedAt));
        }

        if (matches.Count > query.Limit)
        {
            matches.RemoveRange(query.Limit, matches.Count - query.Limit);
        }

        return Task.FromResult<IEnumerable<InboxEntry>>(matches);
    }
    /// <summary>
    /// Executes get unprocessed async.
    /// </summary>

    public Task<IEnumerable<InboxEntry>> GetUnprocessedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || _entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        List<InboxEntry>? matches = null;
        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.Status == InboxStatus.Pending)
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
            matches.Sort(static (left, right) => left.ReceivedAt.CompareTo(right.ReceivedAt));
        }

        if (matches.Count > limit)
        {
            matches.RemoveRange(limit, matches.Count - limit);
        }

        return Task.FromResult<IEnumerable<InboxEntry>>(matches);
    }
    /// <summary>
    /// Executes get unprocessed count async.
    /// </summary>

    public Task<long> GetUnprocessedCountAsync(CancellationToken cancellationToken = default)
    {
        if (_entries.IsEmpty)
        {
            return ZeroTask;
        }

        long count = 0;
        foreach (var kvp in _entries)
        {
            if (kvp.Value.Status == InboxStatus.Pending)
            {
                count++;
            }
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }
    /// <summary>
    /// Executes cleanup old entries async.
    /// </summary>

    public Task CleanupOldEntriesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        if (_entries.IsEmpty)
        {
            return Task.CompletedTask;
        }

        var now = _timeProvider.GetUtcNow();
        var cutoff = now.Subtract(olderThan);

        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.ReceivedAt < cutoff &&
                entry.Status == InboxStatus.Processed &&
                IsOutsideDeduplicationWindow(entry, now))
            {
                _entries.TryRemove(kvp.Key, out _);
            }
        }

        return Task.CompletedTask;
    }

    // Retention never shortens an entry's own deduplication window: removing the
    // entry earlier would let a redelivery inside that window be processed again.
    private static bool IsOutsideDeduplicationWindow(InboxEntry entry, DateTimeOffset now) =>
        entry.Options.DeduplicationWindow is not { } window || entry.ReceivedAt < now.Subtract(window);
}
