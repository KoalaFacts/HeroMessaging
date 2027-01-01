using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Messages;

namespace HeroMessaging.Abstractions.Processing;

/// <summary>
/// High-performance message processor interface using ValueTask
/// </summary>
public interface IMessageProcessor
{
    /// <summary>
    /// Process a message through the pipeline
    /// </summary>
    ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optimized processing context using struct to minimize heap allocations.
/// </summary>
public readonly record struct ProcessingContext
{
    private const string CorrelationIdKey = "CorrelationId";
    private const string CausationIdKey = "CausationId";
    private const string MessageIdKey = "MessageId";

    private readonly ImmutableDictionary<string, object>? _metadata;
    private readonly bool _hasCorrelation;
    private readonly Guid _correlationMessageId;
    private readonly string? _correlationId;
    private readonly string? _causationId;

    /// <summary>
    /// Initializes a new default processing context.
    /// </summary>
    public ProcessingContext()
    {
        Component = string.Empty;
        Handler = null;
        HandlerType = null;
        RetryCount = 0;
        FirstFailureTime = null;
        _metadata = ImmutableDictionary<string, object>.Empty;
        _hasCorrelation = false;
        _correlationMessageId = default;
        _correlationId = null;
        _causationId = null;
    }

    /// <summary>
    /// Initializes a new processing context with the specified component name.
    /// </summary>
    /// <param name="component">The name of the processing component</param>
    /// <param name="metadata">Optional metadata dictionary</param>
    public ProcessingContext(string component, ImmutableDictionary<string, object>? metadata = null)
    {
        Component = component;
        Handler = null;
        HandlerType = null;
        RetryCount = 0;
        FirstFailureTime = null;
        _metadata = metadata ?? ImmutableDictionary<string, object>.Empty;
        _hasCorrelation = false;
        _correlationMessageId = default;
        _correlationId = null;
        _causationId = null;
    }

    private ProcessingContext(
        string component,
        object? handler,
        Type? handlerType,
        int retryCount,
        DateTimeOffset? firstFailureTime,
        ImmutableDictionary<string, object>? metadata,
        bool hasCorrelation,
        Guid correlationMessageId,
        string? correlationId,
        string? causationId)
    {
        Component = component;
        Handler = handler;
        HandlerType = handlerType;
        RetryCount = retryCount;
        FirstFailureTime = firstFailureTime;
        _metadata = metadata;
        _hasCorrelation = hasCorrelation;
        _correlationMessageId = correlationMessageId;
        _correlationId = correlationId;
        _causationId = causationId;
    }

    /// <summary>
    /// Gets the name of the processing component.
    /// </summary>
    public string Component { get; init; }

    /// <summary>
    /// Gets the handler instance processing the message.
    /// </summary>
    public object? Handler { get; init; }

    /// <summary>
    /// Gets the type of the handler processing the message.
    /// </summary>
    public Type? HandlerType { get; init; }

    /// <summary>
    /// Gets the number of retry attempts for this message.
    /// </summary>
    public int RetryCount { get; init; }

    /// <summary>
    /// Gets when the first failure occurred for retry tracking.
    /// </summary>
    public DateTimeOffset? FirstFailureTime { get; init; }

    /// <summary>
    /// Gets the immutable metadata dictionary, including for a default-initialized context.
    /// </summary>
    public ImmutableDictionary<string, object> Metadata
    {
        get => _hasCorrelation ? MaterializeMetadata() : (_metadata ?? ImmutableDictionary<string, object>.Empty);
        init
        {
            _metadata = value;
            _hasCorrelation = false;
            _correlationMessageId = default;
            _correlationId = null;
            _causationId = null;
        }
    }

    /// <summary>
    /// Creates a new context with correlation metadata attached lazily without allocating an immutable dictionary
    /// until <see cref="Metadata"/> is accessed.
    /// </summary>
    /// <param name="messageId">The message identifier.</param>
    /// <param name="correlationId">The correlation identifier, if any.</param>
    /// <param name="causationId">The causation identifier, if any.</param>
    /// <returns>A new context carrying the correlation overlay.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ProcessingContext WithCorrelation(Guid messageId, string? correlationId, string? causationId)
    {
        return new ProcessingContext(
            Component,
            Handler,
            HandlerType,
            RetryCount,
            FirstFailureTime,
            _metadata,
            hasCorrelation: true,
            messageId,
            correlationId,
            causationId);
    }

    /// <summary>
    /// Creates a new context with the specified metadata added.
    /// </summary>
    /// <param name="key">The metadata key</param>
    /// <param name="value">The metadata value</param>
    /// <returns>A new context with the metadata added</returns>
    public ProcessingContext WithMetadata(string key, object value)
    {
        return this with { Metadata = Metadata.SetItem(key, value) };
    }

    /// <summary>
    /// Creates a new context with updated retry information.
    /// </summary>
    /// <param name="retryCount">The current retry count</param>
    /// <param name="firstFailureTime">When the first failure occurred</param>
    /// <returns>A new context with retry information</returns>
    public ProcessingContext WithRetry(int retryCount, DateTimeOffset? firstFailureTime = null)
    {
        return this with
        {
            RetryCount = retryCount,
            FirstFailureTime = firstFailureTime ?? FirstFailureTime
        };
    }

    /// <summary>
    /// Gets a value type metadata value by key.
    /// </summary>
    /// <typeparam name="T">The value type</typeparam>
    /// <param name="key">The metadata key</param>
    /// <returns>The value if found and of correct type; otherwise, null</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? GetMetadata<T>(string key) where T : struct
    {
        if (key is null)
            throw new ArgumentNullException(nameof(key));

        if (_hasCorrelation)
        {
            var comparer = _metadata?.KeyComparer ?? StringComparer.Ordinal;
            if (IsCorrelationKey(key, comparer))
            {
                return default;
            }
        }

        return _metadata is not null && _metadata.TryGetValue(key, out var value) && value is T typedValue
            ? typedValue
            : default(T?);
    }

    /// <summary>
    /// Gets a reference type metadata value by key.
    /// </summary>
    /// <typeparam name="T">The reference type</typeparam>
    /// <param name="key">The metadata key</param>
    /// <returns>The value if found and of correct type; otherwise, null</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? GetMetadataReference<T>(string key) where T : class
    {
        if (key is null)
            throw new ArgumentNullException(nameof(key));

        if (_hasCorrelation)
        {
            var comparer = _metadata?.KeyComparer ?? StringComparer.Ordinal;
            if (comparer.Equals(key, CorrelationIdKey))
                return (_correlationId ?? _correlationMessageId.ToString()) as T;
            if (comparer.Equals(key, CausationIdKey))
                return (_causationId ?? string.Empty) as T;
            if (comparer.Equals(key, MessageIdKey))
                return _correlationMessageId.ToString() as T;
        }

        return _metadata is not null && _metadata.TryGetValue(key, out var value) ? value as T : null;
    }

    private ImmutableDictionary<string, object> MaterializeMetadata()
    {
        var baseMetadata = _metadata ?? ImmutableDictionary<string, object>.Empty;
        var messageId = _correlationMessageId.ToString();
        var builder = baseMetadata.ToBuilder();
        builder[CorrelationIdKey] = _correlationId ?? messageId;
        builder[CausationIdKey] = _causationId ?? string.Empty;
        builder[MessageIdKey] = messageId;
        return builder.ToImmutable();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCorrelationKey(string key, IEqualityComparer<string> comparer)
        => comparer.Equals(key, CorrelationIdKey)
            || comparer.Equals(key, CausationIdKey)
            || comparer.Equals(key, MessageIdKey);
}

/// <summary>
/// Processing result as struct to avoid heap allocations.
/// </summary>
public readonly record struct ProcessingResult
{
    /// <summary>
    /// Gets whether the processing was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Gets the exception if processing failed.
    /// </summary>
    public Exception? Exception { get; init; }

    /// <summary>
    /// Gets an optional result message.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets optional result data.
    /// </summary>
    public object? Data { get; init; }

    /// <summary>
    /// Creates a successful processing result.
    /// </summary>
    /// <param name="message">Optional success message</param>
    /// <param name="data">Optional result data</param>
    /// <returns>A successful processing result</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ProcessingResult Successful(string? message = null, object? data = null)
        => new() { Success = true, Message = message, Data = data };

    /// <summary>
    /// Creates a failed processing result.
    /// </summary>
    /// <param name="exception">The exception that caused the failure</param>
    /// <param name="message">Optional error message</param>
    /// <returns>A failed processing result</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ProcessingResult Failed(Exception exception, string? message = null)
        => new() { Success = false, Exception = exception, Message = message };
}
