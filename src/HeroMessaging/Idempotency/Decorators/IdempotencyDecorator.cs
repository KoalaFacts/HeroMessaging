using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Processing.Decorators;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Idempotency.Decorators;

/// <summary>
/// Optional per-invocation control state attached via <see cref="ProcessingContext.Metadata"/>
/// so wrappers (such as transport consumers) can observe whether the inner handler ran and suppress
/// success caching for non-terminal dispositions (defer, reject, dead-letter, or unsettled manual ack).
/// </summary>
internal sealed class IdempotencyExecutionControl
{
    public const string MetadataKey = "HeroMessaging.Idempotency.ExecutionControl";
    public bool HandlerInvoked { get; set; }
    public bool SuppressSuccessCaching { get; set; }
}

/// <summary>
/// Decorator that adds idempotency support to message processing pipeline.
/// </summary>
/// <remarks>
/// <para>
/// This decorator implements the idempotency pattern by caching processing results
/// and returning cached responses for duplicate requests. This enables exactly-once
/// semantics even in at-least-once delivery scenarios.
/// </para>
/// <para>
/// <strong>Pipeline Order</strong>: This decorator should be positioned early in the pipeline:
/// </para>
/// <list type="number">
/// <item><description>ValidationDecorator - Validate messages first</description></item>
/// <item><description>IdempotencyDecorator - Check cache before expensive operations (this)</description></item>
/// <item><description>RetryDecorator - Avoid retrying cached responses</description></item>
/// <item><description>CircuitBreakerDecorator - Return cached response even if circuit is open</description></item>
/// <item><description>Handler Execution</description></item>
/// </list>
/// <para>
/// <strong>Behavior</strong>:
/// </para>
/// <list type="bullet">
/// <item><description>Cache hit: Returns cached response without invoking inner processor</description></item>
/// <item><description>Cache miss: Executes handler and caches the result per policy configuration</description></item>
/// <item><description>Success: Always cached for <see cref="IIdempotencyPolicy.SuccessTtl"/></description></item>
/// <item><description>Failure: Cached only if <see cref="IIdempotencyPolicy.IsIdempotentFailure"/> returns true</description></item>
/// </list>
/// </remarks>
public sealed class IdempotencyDecorator : MessageProcessorDecorator
{
    /// <summary>
    /// SECURITY: Allowlist of exception types that can be reconstructed from cache.
    /// Using Type.GetType() with untrusted input is dangerous - attackers could
    /// instantiate arbitrary types if they have access to the idempotency store.
    /// Only well-known, safe exception types are allowed.
    /// </summary>
    // Allowlisted exception types and how to recreate each one from its cached message. A factory per type instead
    // of Type.GetType keeps reconstruction trim- and NativeAOT-safe; each uses the same (string) constructor that
    // reflection selected before.
    private static readonly Dictionary<string, Func<string?, Exception>> AllowedExceptionTypes = new(StringComparer.Ordinal)
    {
        [typeof(ArgumentException).FullName ?? nameof(ArgumentException)] = message => new ArgumentException(message),
        [typeof(ArgumentNullException).FullName ?? nameof(ArgumentNullException)] = message => new ArgumentNullException(message),
        [typeof(ArgumentOutOfRangeException).FullName ?? nameof(ArgumentOutOfRangeException)] = message => new ArgumentOutOfRangeException(message),
        [typeof(InvalidOperationException).FullName ?? nameof(InvalidOperationException)] = message => new InvalidOperationException(message),
        [typeof(NotSupportedException).FullName ?? nameof(NotSupportedException)] = message => new NotSupportedException(message),
        [typeof(NotImplementedException).FullName ?? nameof(NotImplementedException)] = message => new NotImplementedException(message),
        [typeof(FormatException).FullName ?? nameof(FormatException)] = message => new FormatException(message),
        [typeof(KeyNotFoundException).FullName ?? nameof(KeyNotFoundException)] = message => new KeyNotFoundException(message),
        [typeof(UnauthorizedAccessException).FullName ?? nameof(UnauthorizedAccessException)] = message => new UnauthorizedAccessException(message),
        [typeof(TimeoutException).FullName ?? nameof(TimeoutException)] = message => new TimeoutException(message),
        [typeof(OperationCanceledException).FullName ?? nameof(OperationCanceledException)] = message => new OperationCanceledException(message),
        [typeof(TaskCanceledException).FullName ?? nameof(TaskCanceledException)] = message => new TaskCanceledException(message),
    };

    private readonly IIdempotencyStore _store;
    private readonly IIdempotencyPolicy _policy;
    private readonly ILogger<IdempotencyDecorator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyDecorator"/> class.
    /// </summary>
    /// <param name="inner">The inner message processor to decorate.</param>
    /// <param name="store">The idempotency store for caching responses.</param>
    /// <param name="policy">The idempotency policy configuration.</param>
    /// <param name="logger">The logger for diagnostic information.</param>
    /// <param name="timeProvider">The time provider for timestamp management.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when any parameter is null.
    /// </exception>
    public IdempotencyDecorator(
        IMessageProcessor inner,
        IIdempotencyStore store,
        IIdempotencyPolicy policy,
        ILogger<IdempotencyDecorator> logger,
        TimeProvider timeProvider)
        : base(inner)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        CompatibilityHelpers.ThrowIfNull(timeProvider);
    }

    /// <inheritdoc />
    public override ValueTask<ProcessingResult> ProcessAsync(
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        // Generate idempotency key
        var idempotencyKey = _policy.KeyGenerator.GenerateKey(message, context);

        // Check cache for existing response
        ValueTask<IdempotencyResponse?> readTask;
        try
        {
            readTask = _store.GetAsync(idempotencyKey, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !ErrorClassifier.IsCritical(ex))
        {
            LogStoreReadFailure(ex, message.MessageId, idempotencyKey);
            return ExecuteAndStoreSyncOrAsync(message, context, idempotencyKey, cancellationToken);
        }

        if (!readTask.IsCompletedSuccessfully)
        {
            return CompleteReadAndProcessAsync(readTask, message, context, idempotencyKey, cancellationToken);
        }

        var cachedResponse = readTask.Result;
        if (cachedResponse != null)
        {
            return new ValueTask<ProcessingResult>(HandleCacheHit(message.MessageId, idempotencyKey, cachedResponse));
        }

        return ExecuteAndStoreSyncOrAsync(message, context, idempotencyKey, cancellationToken);
    }

    private ValueTask<ProcessingResult> ExecuteAndStoreSyncOrAsync(
        IMessage message,
        ProcessingContext context,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Processing message {MessageId} with idempotency key {IdempotencyKey}",
                message.MessageId,
                idempotencyKey);
        }

        var innerTask = _inner.ProcessAsync(message, context, cancellationToken);
        if (!innerTask.IsCompletedSuccessfully)
        {
            return CompleteInnerAndStoreAsync(innerTask, message, context, idempotencyKey, cancellationToken);
        }

        var result = innerTask.Result;
        ValueTask storeTask;
        try
        {
            storeTask = StoreResultAsync(message, context, idempotencyKey, result, cancellationToken);
        }
        catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
        {
            LogStoreWriteFailure(ex, message.MessageId, idempotencyKey);
            return new ValueTask<ProcessingResult>(result);
        }

        if (storeTask.IsCompletedSuccessfully)
        {
            storeTask.GetAwaiter().GetResult();
            return new ValueTask<ProcessingResult>(result);
        }

        return CompleteStoreAsync(storeTask, message.MessageId, idempotencyKey, result);
    }

    private async ValueTask<ProcessingResult> CompleteReadAndProcessAsync(
        ValueTask<IdempotencyResponse?> readTask,
        IMessage message,
        ProcessingContext context,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        IdempotencyResponse? cachedResponse;
        try
        {
            cachedResponse = await readTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !ErrorClassifier.IsCritical(ex))
        {
            LogStoreReadFailure(ex, message.MessageId, idempotencyKey);
            cachedResponse = null;
        }

        if (cachedResponse != null)
        {
            return HandleCacheHit(message.MessageId, idempotencyKey, cachedResponse);
        }

        return await ExecuteAndStoreSyncOrAsync(message, context, idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ProcessingResult> CompleteInnerAndStoreAsync(
        ValueTask<ProcessingResult> innerTask,
        IMessage message,
        ProcessingContext context,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var result = await innerTask.ConfigureAwait(false);
        try
        {
            await StoreResultAsync(message, context, idempotencyKey, result, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
        {
            LogStoreWriteFailure(ex, message.MessageId, idempotencyKey);
        }

        return result;
    }

    private async ValueTask<ProcessingResult> CompleteStoreAsync(
        ValueTask storeTask,
        Guid messageId,
        string idempotencyKey,
        ProcessingResult result)
    {
        try
        {
            await storeTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
        {
            LogStoreWriteFailure(ex, messageId, idempotencyKey);
        }

        return result;
    }

    private ProcessingResult HandleCacheHit(Guid messageId, string idempotencyKey, IdempotencyResponse cachedResponse)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Idempotent request detected for message {MessageId} with key {IdempotencyKey}, returning cached {Status} response",
                messageId,
                idempotencyKey,
                cachedResponse.Status);
        }

        return cachedResponse.Status == IdempotencyStatus.Success
            ? ProcessingResult.Successful(data: cachedResponse.SuccessResult)
            : ReconstructFailure(cachedResponse);
    }

    private void LogStoreReadFailure(Exception ex, Guid messageId, string idempotencyKey)
    {
        _logger.LogWarning(ex,
            "Idempotency store read failed for message {MessageId} with key {IdempotencyKey}; processing without deduplication",
            messageId,
            idempotencyKey);
    }

    private void LogStoreWriteFailure(Exception ex, Guid messageId, string idempotencyKey)
    {
        _logger.LogWarning(ex,
            "Idempotency store write failed for message {MessageId} with key {IdempotencyKey}; a redelivery will be processed again",
            messageId,
            idempotencyKey);
    }

    private ValueTask StoreResultAsync(IMessage message, ProcessingContext context, string idempotencyKey,
        ProcessingResult result, CancellationToken cancellationToken)
    {
        if (result.Success)
        {
            if (context.GetMetadataReference<IdempotencyExecutionControl>(IdempotencyExecutionControl.MetadataKey) is { SuppressSuccessCaching: true })
            {
                return default;
            }

            var storeTask = _store.StoreSuccessAsync(
                idempotencyKey,
                result.Data,
                _policy.SuccessTtl,
                cancellationToken);

            if (storeTask.IsCompletedSuccessfully)
            {
                storeTask.GetAwaiter().GetResult();
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Stored successful result for message {MessageId} with TTL {SuccessTtl}",
                        message.MessageId,
                        _policy.SuccessTtl);
                }

                return default;
            }

            return CompleteStoreSuccessAsync(storeTask, message.MessageId);
        }

        if (_policy.CacheFailures &&
            result.Exception != null &&
            !IdempotencyFailureClassifier.IsNonCacheable(result.Exception) &&
            _policy.IsIdempotentFailure(result.Exception))
        {
            var storeTask = _store.StoreFailureAsync(
                idempotencyKey,
                result.Exception,
                _policy.FailureTtl,
                cancellationToken);

            if (storeTask.IsCompletedSuccessfully)
            {
                storeTask.GetAwaiter().GetResult();
                LogStoredFailure(message.MessageId, result.Exception);
                return default;
            }

            return CompleteStoreFailureAsync(storeTask, message.MessageId, result.Exception);
        }

        return default;
    }

    private async ValueTask CompleteStoreSuccessAsync(ValueTask storeTask, Guid messageId)
    {
        await storeTask.ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Stored successful result for message {MessageId} with TTL {SuccessTtl}",
                messageId,
                _policy.SuccessTtl);
        }
    }

    private async ValueTask CompleteStoreFailureAsync(ValueTask storeTask, Guid messageId, Exception exception)
    {
        await storeTask.ConfigureAwait(false);
        LogStoredFailure(messageId, exception);
    }

    private void LogStoredFailure(Guid messageId, Exception exception)
    {
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "Stored idempotent failure for message {MessageId} with TTL {FailureTtl}: {ExceptionType}",
                messageId,
                _policy.FailureTtl,
                exception.GetType().Name);
        }
    }

    /// <summary>
    /// Reconstructs an exception from cached failure information.
    /// SECURITY: Only reconstructs exception types from the allowlist to prevent
    /// arbitrary type instantiation attacks.
    /// </summary>
    private static ProcessingResult ReconstructFailure(IdempotencyResponse cachedResponse)
    {
        Exception exception;

        var failureType = cachedResponse.FailureType ?? string.Empty;

        try
        {
            // SECURITY: Only allow reconstruction of explicitly allowlisted exception types
            // to prevent arbitrary type instantiation via Type.GetType() with untrusted input
            if (AllowedExceptionTypes.TryGetValue(failureType, out var create))
            {
                return ProcessingResult.Failed(create(cachedResponse.FailureMessage), "Idempotent cached failure");
            }

            // For unknown or non-allowlisted exception types, create a safe wrapper
            exception = new Exception($"[{failureType}] {cachedResponse.FailureMessage}");
        }
        catch
        {
            // If reconstruction fails, create a generic exception with the cached message
            exception = new Exception(
                $"[{cachedResponse.FailureType}] {cachedResponse.FailureMessage}");
        }

        return ProcessingResult.Failed(exception, "Idempotent cached failure");
    }
}
