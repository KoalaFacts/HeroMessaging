using System.Collections.Concurrent;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Messages;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.ErrorHandling;
/// <summary>
/// Represents the in memory dead letter queue type.
/// </summary>

public class InMemoryDeadLetterQueue(ILogger<InMemoryDeadLetterQueue> logger, TimeProvider timeProvider) : IDeadLetterQueue
{
    private static readonly Task<bool> TrueTask = Task.FromResult(true);
    private static readonly Task<bool> FalseTask = Task.FromResult(false);
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);

    private static class EmptyDeadLetters<T> where T : IMessage
    {
        public static readonly Task<IEnumerable<DeadLetterEntry<T>>> Instance =
            Task.FromResult<IEnumerable<DeadLetterEntry<T>>>(Array.Empty<DeadLetterEntry<T>>());
    }

    private readonly ConcurrentDictionary<string, object> _deadLetters = new();
    /// <summary>
    /// Represents logger.
    /// </summary>
    private readonly ILogger<InMemoryDeadLetterQueue> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    /// <summary>
    /// Executes send to dead letter async.
    /// </summary>

    public Task<string> SendToDeadLetterAsync<T>(T message, DeadLetterContext context, CancellationToken cancellationToken = default) where T : IMessage
    {
        var entry = new DeadLetterEntry<T>
        {
            Id = Guid.NewGuid().ToString(),
            Message = message,
            Context = context,
            CreatedAt = _timeProvider.GetUtcNow(),
            Status = DeadLetterStatus.Active
        };

        _deadLetters[entry.Id] = entry;

        _logger.LogWarning("Message {MessageId} sent to dead letter queue. Reason: {Reason}",
            message.MessageId, context.Reason);

        return Task.FromResult(entry.Id);
    }
    /// <summary>
    /// Executes get dead letters async.
    /// </summary>

    public Task<IEnumerable<DeadLetterEntry<T>>> GetDeadLettersAsync<T>(int limit = 100, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (limit <= 0 || _deadLetters.IsEmpty)
            return EmptyDeadLetters<T>.Instance;

        List<DeadLetterEntry<T>>? entries = null;
        foreach (var kvp in _deadLetters)
        {
            if (kvp.Value is DeadLetterEntry<T> typed && typed.Status == DeadLetterStatus.Active)
            {
                (entries ??= []).Add(typed);
            }
        }

        if (entries is null)
            return EmptyDeadLetters<T>.Instance;

        if (entries.Count > 1)
        {
            entries.Sort(static (left, right) => right.CreatedAt.CompareTo(left.CreatedAt));
        }

        if (entries.Count > limit)
        {
            entries.RemoveRange(limit, entries.Count - limit);
        }

        return Task.FromResult<IEnumerable<DeadLetterEntry<T>>>(entries);
    }
    /// <summary>
    /// Executes retry async.
    /// </summary>

    public Task<bool> RetryAsync<T>(string deadLetterId, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (_deadLetters.TryGetValue(deadLetterId, out var entry))
        {
            if (entry is DeadLetterEntry<T> typedEntry)
            {
                var updatedEntry = typedEntry with
                {
                    Status = DeadLetterStatus.Retried,
                    RetriedAt = _timeProvider.GetUtcNow()
                };
                _deadLetters[deadLetterId] = updatedEntry;

                _logger.LogInformation("Dead letter entry {DeadLetterId} marked for retry", deadLetterId);
                return TrueTask;
            }
        }

        return FalseTask;
    }
    /// <summary>
    /// Executes discard async.
    /// </summary>

    public Task<bool> DiscardAsync<T>(string deadLetterId, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (_deadLetters.TryGetValue(deadLetterId, out var entry))
        {
            if (entry is DeadLetterEntry<T> typedEntry)
            {
                var updatedEntry = typedEntry with
                {
                    Status = DeadLetterStatus.Discarded,
                    DiscardedAt = _timeProvider.GetUtcNow()
                };
                _deadLetters[deadLetterId] = updatedEntry;

                _logger.LogInformation("Dead letter entry {DeadLetterId} discarded", deadLetterId);
                return TrueTask;
            }
        }

        return FalseTask;
    }
    /// <summary>
    /// Executes get dead letter count async.
    /// </summary>

    public Task<long> GetDeadLetterCountAsync(CancellationToken cancellationToken = default)
    {
        if (_deadLetters.IsEmpty)
            return ZeroTask;

        long count = 0;
        foreach (var kvp in _deadLetters)
        {
            if (((IDeadLetterEntry)kvp.Value).Status == DeadLetterStatus.Active)
                count++;
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }
    /// <summary>
    /// Executes get statistics async.
    /// </summary>

    public Task<DeadLetterStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var countByComponent = new Dictionary<string, long>();
        var countByReason = new Dictionary<string, long>();
        var totalCount = 0;
        var activeCount = 0;
        var retriedCount = 0;
        var discardedCount = 0;
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;

        foreach (var kvp in _deadLetters)
        {
            var entry = (IDeadLetterEntry)kvp.Value;
            totalCount++;

            if (entry.Status == DeadLetterStatus.Active)
                activeCount++;
            else if (entry.Status == DeadLetterStatus.Retried)
                retriedCount++;
            else if (entry.Status == DeadLetterStatus.Discarded)
                discardedCount++;

            var component = entry.Context.Component;
            countByComponent[component] = countByComponent.TryGetValue(component, out var compCount) ? compCount + 1 : 1;

            var rawReason = entry.Context.Reason;
            var reasonKey = rawReason.Length > 50 ? rawReason[..50] + "..." : rawReason;
            countByReason[reasonKey] = countByReason.TryGetValue(reasonKey, out var reasonCount) ? reasonCount + 1 : 1;

            var createdAt = entry.CreatedAt;
            if (!oldest.HasValue || createdAt < oldest.Value)
                oldest = createdAt;
            if (!newest.HasValue || createdAt > newest.Value)
                newest = createdAt;
        }

        var stats = new DeadLetterStatistics
        {
            TotalCount = totalCount,
            ActiveCount = activeCount,
            RetriedCount = retriedCount,
            DiscardedCount = discardedCount,
            CountByComponent = countByComponent,
            CountByReason = countByReason,
            OldestEntry = oldest,
            NewestEntry = newest
        };

        return Task.FromResult(stats);
    }
}
