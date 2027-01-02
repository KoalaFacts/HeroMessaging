using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Scheduling;

namespace HeroMessaging.Scheduling;

/// <summary>
/// In-memory implementation of scheduled message storage.
/// </summary>
/// <remarks>
/// This implementation uses ConcurrentDictionary for thread-safe storage and is suitable
/// for development and testing. Messages are not persisted and will be lost on restart.
/// </remarks>
public sealed class InMemoryScheduledMessageStorage : IScheduledMessageStorage
{
    private static readonly Task<IReadOnlyList<ScheduledMessageEntry>> EmptyEntriesTask =
        Task.FromResult<IReadOnlyList<ScheduledMessageEntry>>(Array.Empty<ScheduledMessageEntry>());
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);
    private static readonly Task<bool> TrueTask = Task.FromResult(true);
    private static readonly Task<bool> FalseTask = Task.FromResult(false);
    private readonly ConcurrentDictionary<Guid, ScheduledMessageEntry> _storage;
    private readonly TimeProvider _timeProvider;
    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryScheduledMessageStorage"/> class.
    /// </summary>

    public InMemoryScheduledMessageStorage(TimeProvider timeProvider)
    {
        _storage = new ConcurrentDictionary<Guid, ScheduledMessageEntry>();
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }
    /// <summary>
    /// Executes add async.
    /// </summary>

    public Task<ScheduledMessageEntry> AddAsync(ScheduledMessage message, CancellationToken cancellationToken = default)
    {
        if (message == null) throw new ArgumentNullException(nameof(message));

        var entry = new ScheduledMessageEntry
        {
            ScheduleId = message.ScheduleId,
            Message = message,
            Status = ScheduledMessageStatus.Pending,
            LastUpdated = _timeProvider.GetUtcNow()
        };

        if (!_storage.TryAdd(message.ScheduleId, entry))
        {
            throw new InvalidOperationException($"Message with ScheduleId {message.ScheduleId} already exists");
        }

        return Task.FromResult(entry);
    }
    /// <summary>
    /// Executes get due async.
    /// </summary>

    public Task<IReadOnlyList<ScheduledMessageEntry>> GetDueAsync(
        DateTimeOffset asOf,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0 || _storage.IsEmpty)
            return EmptyEntriesTask;

        List<ScheduledMessageEntry>? dueMessages = null;
        foreach (var kvp in _storage)
        {
            var entry = kvp.Value;
            if (entry.Status == ScheduledMessageStatus.Pending && entry.Message.DeliverAt <= asOf)
            {
                (dueMessages ??= []).Add(entry);
            }
        }

        if (dueMessages is null)
            return EmptyEntriesTask;

        if (dueMessages.Count > 1)
        {
            dueMessages.Sort(static (left, right) =>
            {
                var deliverCmp = left.Message.DeliverAt.CompareTo(right.Message.DeliverAt);
                return deliverCmp != 0 ? deliverCmp : right.Message.Options.Priority.CompareTo(left.Message.Options.Priority);
            });
        }

        if (dueMessages.Count > limit)
        {
            dueMessages.RemoveRange(limit, dueMessages.Count - limit);
        }

        return Task.FromResult<IReadOnlyList<ScheduledMessageEntry>>(dueMessages);
    }
    /// <summary>
    /// Executes get async.
    /// </summary>

    public Task<ScheduledMessageEntry?> GetAsync(Guid scheduleId, CancellationToken cancellationToken = default)
    {
        _storage.TryGetValue(scheduleId, out var entry);
        return Task.FromResult<ScheduledMessageEntry?>(entry);
    }
    /// <summary>
    /// Executes cancel async.
    /// </summary>

    public Task<bool> CancelAsync(Guid scheduleId, CancellationToken cancellationToken = default)
    {
        if (_storage.TryGetValue(scheduleId, out var entry))
        {
            // Only cancel if pending
            if (entry.Status == ScheduledMessageStatus.Pending)
            {
                entry.Status = ScheduledMessageStatus.Cancelled;
                entry.LastUpdated = _timeProvider.GetUtcNow();
                return TrueTask;
            }
        }

        return FalseTask;
    }
    /// <summary>
    /// Executes mark delivered async.
    /// </summary>

    public Task<bool> MarkDeliveredAsync(Guid scheduleId, CancellationToken cancellationToken = default)
    {
        if (_storage.TryGetValue(scheduleId, out var entry))
        {
            var now = _timeProvider.GetUtcNow();
            entry.Status = ScheduledMessageStatus.Delivered;
            entry.DeliveredAt = now;
            entry.LastUpdated = now;
            return TrueTask;
        }

        return FalseTask;
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public Task<bool> MarkFailedAsync(Guid scheduleId, string error, CancellationToken cancellationToken = default)
    {
        if (_storage.TryGetValue(scheduleId, out var entry))
        {
            entry.Status = ScheduledMessageStatus.Failed;
            entry.ErrorMessage = error;
            entry.LastUpdated = _timeProvider.GetUtcNow();
            return TrueTask;
        }

        return FalseTask;
    }
    /// <summary>
    /// Executes get pending count async.
    /// </summary>

    public Task<long> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        if (_storage.IsEmpty)
            return ZeroTask;

        long count = 0;
        foreach (var kvp in _storage)
        {
            if (kvp.Value.Status == ScheduledMessageStatus.Pending)
                count++;
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }
    /// <summary>
    /// Executes query async.
    /// </summary>

    public Task<IReadOnlyList<ScheduledMessageEntry>> QueryAsync(
        ScheduledMessageQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query == null) throw new ArgumentNullException(nameof(query));

        if (_storage.IsEmpty)
            return EmptyEntriesTask;

        var offset = query.Offset;
        var limit = query.Limit;
        var skipped = 0;
        List<ScheduledMessageEntry>? list = null;

        foreach (var kvp in _storage)
        {
            var entry = kvp.Value;

            if (query.Status.HasValue && entry.Status != query.Status.Value)
                continue;

            if (!string.IsNullOrEmpty(query.Destination) && entry.Message.Options.Destination != query.Destination)
                continue;

            if (!string.IsNullOrEmpty(query.MessageType) && entry.Message.Message.GetType().Name != query.MessageType)
                continue;

            if (query.DeliverAfter.HasValue && entry.Message.DeliverAt < query.DeliverAfter.Value)
                continue;

            if (query.DeliverBefore.HasValue && entry.Message.DeliverAt > query.DeliverBefore.Value)
                continue;

            if (offset > 0 && skipped < offset)
            {
                skipped++;
                continue;
            }

            (list ??= []).Add(entry);

            if (limit > 0 && list.Count >= limit)
                break;
        }

        return list is null ? EmptyEntriesTask : Task.FromResult<IReadOnlyList<ScheduledMessageEntry>>(list);
    }
    /// <summary>
    /// Executes cleanup async.
    /// </summary>

    public Task<long> CleanupAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        if (_storage.IsEmpty)
            return ZeroTask;

        long removed = 0;
        foreach (var kvp in _storage)
        {
            var entry = kvp.Value;
            if ((entry.Status == ScheduledMessageStatus.Delivered || entry.Status == ScheduledMessageStatus.Cancelled)
                && entry.LastUpdated < olderThan
                && _storage.TryRemove(kvp.Key, out _))
            {
                removed++;
            }
        }

        return removed == 0 ? ZeroTask : Task.FromResult(removed);
    }
}
