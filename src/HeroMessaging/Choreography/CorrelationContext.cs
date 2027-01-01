namespace HeroMessaging.Choreography;

/// <summary>
/// Ambient context for tracking correlation and causation information during message processing
/// Uses AsyncLocal to flow context through async operations without explicit passing
/// </summary>
public static class CorrelationContext
{
    private static readonly AsyncLocal<CorrelationEntry?> CurrentEntry = new();

    /// <summary>
    /// Gets the current correlation state
    /// </summary>
    public static CorrelationState? Current
    {
        get => CurrentEntry.Value?.GetState();
        private set => CurrentEntry.Value = value is null ? null : new CorrelationEntry(value);
    }

    /// <summary>
    /// Gets the current CorrelationId if available
    /// </summary>
    public static string? CurrentCorrelationId => CurrentEntry.Value?.GetCorrelationId();

    /// <summary>
    /// Gets the current MessageId (which becomes the CausationId for new messages)
    /// </summary>
    public static string? CurrentMessageId => CurrentEntry.Value?.GetMessageIdString();

    /// <summary>
    /// Sets the correlation context from an incoming message
    /// </summary>
    /// <param name="correlationId">Correlation identifier from the message</param>
    /// <param name="messageId">Message identifier (becomes CausationId for descendant messages)</param>
    /// <returns>Disposable scope for automatic cleanup</returns>
    public static IDisposable BeginScope(string? correlationId, string messageId)
    {
        var previousEntry = CurrentEntry.Value;
        CurrentEntry.Value = new CorrelationEntry(new CorrelationState(correlationId, messageId));
        return new CorrelationScope(previousEntry);
    }

    internal static Scope BeginStructScope(string? correlationId, string messageId)
    {
        var previousEntry = CurrentEntry.Value;
        CurrentEntry.Value = new CorrelationEntry(new CorrelationState(correlationId, messageId));
        return new Scope(previousEntry);
    }

    internal static Scope BeginMessageScope(Abstractions.Messages.IMessage message)
    {
        var previousEntry = CurrentEntry.Value;
        CurrentEntry.Value = new CorrelationEntry(message.MessageId, message.CorrelationId);
        return new Scope(previousEntry);
    }

    internal struct Scope : IDisposable
    {
        private readonly CorrelationEntry? _previousEntry;
        private bool _disposed;

        internal Scope(CorrelationEntry? previousEntry)
        {
            _previousEntry = previousEntry;
            _disposed = false;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                CurrentEntry.Value = _previousEntry;
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// Creates a correlation context scope from a message
    /// </summary>
    public static IDisposable BeginScope(Abstractions.Messages.IMessage message)
    {
        var previousEntry = CurrentEntry.Value;
        CurrentEntry.Value = new CorrelationEntry(message.MessageId, message.CorrelationId);
        return new CorrelationScope(previousEntry);
    }

    /// <summary>
    /// Clears the current correlation context
    /// </summary>
    internal static void Clear()
    {
        CurrentEntry.Value = null;
    }

    internal sealed class CorrelationEntry
    {
        private CorrelationState? _state;
        private readonly Guid _messageId;
        private readonly string? _rawCorrelationId;
        private string? _messageIdString;

        internal CorrelationEntry(CorrelationState state)
        {
            _state = state;
        }

        internal CorrelationEntry(Guid messageId, string? rawCorrelationId)
        {
            _messageId = messageId;
            _rawCorrelationId = rawCorrelationId;
        }

        internal string GetMessageIdString()
        {
            var state = Volatile.Read(ref _state);
            if (state is not null)
            {
                return state.MessageId;
            }

            var cached = Volatile.Read(ref _messageIdString);
            if (cached is not null)
            {
                return cached;
            }

            var created = _messageId.ToString();
            return Interlocked.CompareExchange(ref _messageIdString, created, null) ?? created;
        }

        internal string? GetCorrelationId()
        {
            var state = Volatile.Read(ref _state);
            if (state is not null)
            {
                return state.CorrelationId;
            }

            return string.IsNullOrEmpty(_rawCorrelationId) ? GetMessageIdString() : _rawCorrelationId;
        }

        internal CorrelationState GetState()
        {
            var state = Volatile.Read(ref _state);
            if (state is not null)
            {
                return state;
            }

            var messageId = GetMessageIdString();
            var correlationId = string.IsNullOrEmpty(_rawCorrelationId) ? messageId : _rawCorrelationId;
            var created = new CorrelationState(correlationId, messageId);
            return Interlocked.CompareExchange(ref _state, created, null) ?? created;
        }
    }

    /// <summary>
    /// Disposable scope for automatic context cleanup
    /// </summary>
    private class CorrelationScope : IDisposable
    {
        private readonly CorrelationEntry? _previousEntry;
        private bool _disposed;

        public CorrelationScope(CorrelationEntry? previousEntry)
        {
            _previousEntry = previousEntry;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                CurrentEntry.Value = _previousEntry;
                _disposed = true;
            }
        }
    }
}

/// <summary>
/// Immutable state for correlation tracking
/// </summary>
/// <param name="CorrelationId">Correlation identifier linking related messages</param>
/// <param name="MessageId">Current message ID (becomes CausationId for descendant messages)</param>
public record CorrelationState(string? CorrelationId, string MessageId);
