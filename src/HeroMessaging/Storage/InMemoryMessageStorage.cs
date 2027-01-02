using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Storage;

/// <summary>
/// Represents the in memory message storage type.
/// </summary>
public class InMemoryMessageStorage : IMessageStorage
{
    /// <summary>
    /// Represents messages.
    /// </summary>
    private readonly ConcurrentDictionary<string, StoredMessage> _messages = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryMessageStorage"/> class.
    /// </summary>
    public InMemoryMessageStorage(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Executes store async.
    /// </summary>
    public Task<string> StoreAsync(IMessage message, MessageStorageOptions? options = null, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString();
        var now = _timeProvider.GetUtcNow();
        var stored = new StoredMessage
        {
            Id = id,
            Message = message,
            StoredAt = now,
            Collection = options?.Collection,
            Metadata = options?.Metadata,
            ExpiresAt = options?.Ttl.HasValue == true ? now.Add(options.Ttl.Value) : null
        };

        _messages[id] = stored;
        return Task.FromResult(id);
    }

    /// <summary>
    /// Executes retrieve async.
    /// </summary>
    public Task<T?> RetrieveAsync<T>(string messageId, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (_messages.TryGetValue(messageId, out var stored))
        {
            // At or past expiry time, message is considered expired
            if (stored.ExpiresAt.HasValue && stored.ExpiresAt <= _timeProvider.GetUtcNow())
            {
                _messages.TryRemove(messageId, out _);
                return Task.FromResult<T?>(default);
            }

            // Check if the stored message is of the requested type
            if (stored.Message is T typedMessage)
            {
                return Task.FromResult<T?>(typedMessage);
            }

            // Return null if the types don't match
            return Task.FromResult<T?>(default);
        }

        return Task.FromResult<T?>(default);
    }

    /// <summary>
    /// Executes query async.
    /// </summary>
    public Task<IEnumerable<T>> QueryAsync<T>(MessageQuery query, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (_messages.IsEmpty)
        {
            return Task.FromResult<IEnumerable<T>>(Array.Empty<T>());
        }

        List<StoredMessage>? matches = null;
        foreach (var kvp in _messages)
        {
            var m = kvp.Value;
            if (query.Collection != null && m.Collection != query.Collection)
            {
                continue;
            }

            if (query.FromTimestamp.HasValue && m.Message.Timestamp < query.FromTimestamp.Value)
            {
                continue;
            }

            if (query.ToTimestamp.HasValue && m.Message.Timestamp > query.ToTimestamp.Value)
            {
                continue;
            }

            if (query.MetadataFilters != null)
            {
                var matchedAll = true;
                foreach (var filter in query.MetadataFilters)
                {
                    if (m.Metadata is null ||
                        !m.Metadata.TryGetValue(filter.Key, out var value) ||
                        value is null ||
                        !value.Equals(filter.Value))
                    {
                        matchedAll = false;
                        break;
                    }
                }

                if (!matchedAll)
                {
                    continue;
                }
            }

            (matches ??= []).Add(m);
        }

        if (matches is null)
        {
            return Task.FromResult<IEnumerable<T>>(Array.Empty<T>());
        }

        if (query.OrderBy != null && matches.Count > 1)
        {
            if (string.Equals(query.OrderBy, "timestamp", StringComparison.OrdinalIgnoreCase))
            {
                var ascending = query.Ascending;
                matches.Sort((left, right) => ascending
                    ? left.Message.Timestamp.CompareTo(right.Message.Timestamp)
                    : right.Message.Timestamp.CompareTo(left.Message.Timestamp));
            }
            else if (string.Equals(query.OrderBy, "storedat", StringComparison.OrdinalIgnoreCase))
            {
                var ascending = query.Ascending;
                matches.Sort((left, right) => ascending
                    ? left.StoredAt.CompareTo(right.StoredAt)
                    : right.StoredAt.CompareTo(left.StoredAt));
            }
        }

        var start = query.Offset is > 0 ? query.Offset.Value : 0;
        if (start >= matches.Count)
        {
            return Task.FromResult<IEnumerable<T>>(Array.Empty<T>());
        }

        var remaining = matches.Count - start;
        var take = query.Limit.HasValue ? Math.Min(Math.Max(0, query.Limit.Value), remaining) : remaining;
        if (take == 0)
        {
            return Task.FromResult<IEnumerable<T>>(Array.Empty<T>());
        }

        var typedResults = new T[take];
        for (var i = 0; i < take; i++)
        {
            typedResults[i] = (T)matches[start + i].Message;
        }

        return Task.FromResult<IEnumerable<T>>(typedResults);
    }

    /// <summary>
    /// Executes delete async.
    /// </summary>
    public Task<bool> DeleteAsync(string messageId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_messages.TryRemove(messageId, out _));
    }

    /// <summary>
    /// Executes update async.
    /// </summary>
    public Task<bool> UpdateAsync(string messageId, IMessage message, CancellationToken cancellationToken = default)
    {
        if (_messages.TryGetValue(messageId, out var stored))
        {
            stored.Message = message;
            stored.UpdatedAt = _timeProvider.GetUtcNow();
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// Executes exists async.
    /// </summary>
    public Task<bool> ExistsAsync(string messageId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_messages.ContainsKey(messageId));
    }

    /// <summary>
    /// Executes count async.
    /// </summary>
    public async Task<long> CountAsync(MessageQuery? query = null, CancellationToken cancellationToken = default)
    {
        if (query == null)
        {
            return _messages.Count;
        }

        var results = await QueryAsync<IMessage>(query, cancellationToken).ConfigureAwait(false);
        return results is ICollection<IMessage> collection ? collection.Count : results.Count();
    }

    /// <summary>
    /// Executes clear async.
    /// </summary>
    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _messages.Clear();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Executes store async.
    /// </summary>
    Task ITransactionalMessageStorage.StoreAsync(IMessage message, IStorageTransaction? transaction, CancellationToken cancellationToken)
    {
        // Store using the message's own MessageId
        var now = _timeProvider.GetUtcNow();
        var stored = new StoredMessage
        {
            Id = message.MessageId.ToString(),
            Message = message,
            StoredAt = now,
            ExpiresAt = null
        };
        _messages[stored.Id] = stored;
        return Task.CompletedTask;
    }

    Task<IMessage?> ITransactionalMessageStorage.RetrieveAsync(Guid messageId, IStorageTransaction? transaction, CancellationToken cancellationToken)
    {
        return RetrieveAsync<IMessage>(messageId.ToString(), cancellationToken);
    }

    /// <summary>
    /// Executes query async.
    /// </summary>
    async Task<List<IMessage>> ITransactionalMessageStorage.QueryAsync(MessageQuery query, CancellationToken cancellationToken)
    {
        var results = await QueryAsync<IMessage>(query, cancellationToken).ConfigureAwait(false);
        return [.. results];
    }

    /// <summary>
    /// Executes delete async.
    /// </summary>
    async Task ITransactionalMessageStorage.DeleteAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await DeleteAsync(messageId.ToString(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes begin transaction async.
    /// </summary>
    public Task<IStorageTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IStorageTransaction>(new InMemoryTransaction());
    }

    private class StoredMessage
    {
        public string Id { get; set; } = null!;
        public IMessage Message { get; set; } = null!;
        public DateTimeOffset StoredAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string? Collection { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
    }

    private class InMemoryTransaction : IStorageTransaction
    {
        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            // No resources to dispose for in-memory transaction
        }
    }
}
