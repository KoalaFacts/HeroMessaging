using System.Collections.Concurrent;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Storage;
/// <summary>
/// Represents the in memory outbox storage type.
/// </summary>

public class InMemoryOutboxStorage : IOutboxStorage
{
    private static readonly Task<IEnumerable<OutboxEntry>> EmptyEntriesTask = Task.FromResult<IEnumerable<OutboxEntry>>(Array.Empty<OutboxEntry>());
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);

    /// <summary>
    /// Represents entries.
    /// </summary>
    private readonly ConcurrentDictionary<string, OutboxEntry> _entries = new();
    private readonly TimeProvider _timeProvider;
    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryOutboxStorage"/> class.
    /// </summary>

    public InMemoryOutboxStorage(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }
    /// <summary>
    /// Executes add async.
    /// </summary>

    public Task<OutboxEntry> AddAsync(IMessage message, OutboxOptions options, CancellationToken cancellationToken = default)
    {
        var entry = new OutboxEntry
        {
            Id = Guid.NewGuid().ToString(),
            Message = message,
            Options = options,
            Status = OutboxStatus.Pending,
            CreatedAt = _timeProvider.GetUtcNow()
        };

        _entries[entry.Id] = entry;
        return Task.FromResult(entry);
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public Task<IEnumerable<OutboxEntry>> GetPendingAsync(OutboxQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Limit <= 0 || _entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        var status = query.Status.HasValue
            ? query.Status.Value switch
            {
                OutboxStatus.Pending => OutboxStatus.Pending,
                OutboxStatus.Processing => OutboxStatus.Processing,
                OutboxStatus.Processed => OutboxStatus.Processed,
                OutboxStatus.Failed => OutboxStatus.Failed,
                _ => OutboxStatus.Pending
            }
            : OutboxStatus.Pending;

        var now = _timeProvider.GetUtcNow();
        List<OutboxEntry>? matches = null;

        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.Status != status)
            {
                continue;
            }

            if (entry.NextRetryAt is { } nextRetry && nextRetry > now)
            {
                continue;
            }

            if (query.OlderThan.HasValue && entry.CreatedAt >= query.OlderThan.Value)
            {
                continue;
            }

            if (query.NewerThan.HasValue && entry.CreatedAt <= query.NewerThan.Value)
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
            matches.Sort(static (left, right) =>
            {
                var byPriority = right.Options.Priority.CompareTo(left.Options.Priority);
                return byPriority != 0 ? byPriority : left.CreatedAt.CompareTo(right.CreatedAt);
            });
        }

        if (matches.Count > query.Limit)
        {
            matches.RemoveRange(query.Limit, matches.Count - query.Limit);
        }

        return Task.FromResult<IEnumerable<OutboxEntry>>(matches);
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public Task<IEnumerable<OutboxEntry>> GetPendingAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || _entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        var now = _timeProvider.GetUtcNow();
        List<OutboxEntry>? matches = null;

        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.Status == OutboxStatus.Pending && (entry.NextRetryAt is null || entry.NextRetryAt <= now))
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
                return byPriority != 0 ? byPriority : left.CreatedAt.CompareTo(right.CreatedAt);
            });
        }

        if (matches.Count > limit)
        {
            matches.RemoveRange(limit, matches.Count - limit);
        }

        return Task.FromResult<IEnumerable<OutboxEntry>>(matches);
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public Task<bool> MarkProcessedAsync(string entryId, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(entryId, out var entry))
        {
            entry.Status = OutboxStatus.Processed;
            entry.ProcessedAt = _timeProvider.GetUtcNow();
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public Task<bool> MarkFailedAsync(string entryId, string error, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(entryId, out var entry))
        {
            entry.Status = OutboxStatus.Failed;
            entry.LastError = error;
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes update retry count async.
    /// </summary>

    public Task<bool> UpdateRetryCountAsync(string entryId, int retryCount, DateTimeOffset? nextRetry = null, CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(entryId, out var entry))
        {
            entry.RetryCount = retryCount;
            entry.NextRetryAt = nextRetry;

            entry.Status = retryCount >= entry.Options.MaxRetries ? OutboxStatus.Failed : OutboxStatus.Pending;

            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes get pending count async.
    /// </summary>

    public Task<long> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        if (_entries.IsEmpty)
        {
            return ZeroTask;
        }

        long count = 0;
        foreach (var kvp in _entries)
        {
            if (kvp.Value.Status == OutboxStatus.Pending)
            {
                count++;
            }
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }
    /// <summary>
    /// Executes get failed async.
    /// </summary>

    public Task<IEnumerable<OutboxEntry>> GetFailedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || _entries.IsEmpty)
        {
            return EmptyEntriesTask;
        }

        List<OutboxEntry>? matches = null;
        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.Status == OutboxStatus.Failed)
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
            matches.Sort(static (left, right) => left.CreatedAt.CompareTo(right.CreatedAt));
        }

        if (matches.Count > limit)
        {
            matches.RemoveRange(limit, matches.Count - limit);
        }

        return Task.FromResult<IEnumerable<OutboxEntry>>(matches);
    }
}
