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
    public override async ValueTask<ProcessingResult> ProcessAsync(
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken = default)
    {
        // Generate idempotency key
        var idempotencyKey = _policy.KeyGenerator.GenerateKey(message, context);

        // Check cache for existing response
        IdempotencyResponse? cachedResponse;
        try
        {
            cachedResponse = await _store.GetAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !ErrorClassifier.IsCritical(ex))
        {
            // An unavailable store must not stop processing: run the handler without deduplication.
            _logger.LogWarning(ex,
                "Idempotency store read failed for message {MessageId} with key {IdempotencyKey}; processing without deduplication",
                message.MessageId,
                idempotencyKey);
            cachedResponse = null;
        }

        if (cachedResponse != null)
        {
            _logger.LogInformation(
                "Idempotent request detected for message {MessageId} with key {IdempotencyKey}, returning cached {Status} response",
                message.MessageId,
                idempotencyKey,
                cachedResponse.Status);

            return cachedResponse.Status == IdempotencyStatus.Success
                ? ProcessingResult.Successful(data: cachedResponse.SuccessResult)
                : ReconstructFailure(cachedResponse);
        }

        // Execute inner processor
        _logger.LogDebug(
            "Processing message {MessageId} with idempotency key {IdempotencyKey}",
            message.MessageId,
            idempotencyKey);

        var result = await _inner.ProcessAsync(message, context, cancellationToken).ConfigureAwait(false);

        // Store result based on outcome and policy. The handler has already run, so a failed or
        // cancelled write is logged and never replaces the handler's real result.
        try
        {
            await StoreResultAsync(message, context, idempotencyKey, result, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
        {
            _logger.LogWarning(ex,
                "Idempotency store write failed for message {MessageId} with key {IdempotencyKey}; a redelivery will be processed again",
                message.MessageId,
                idempotencyKey);
        }

        return result;
    }

    private async ValueTask StoreResultAsync(IMessage message, ProcessingContext context, string idempotencyKey,
        ProcessingResult result, CancellationToken cancellationToken)
    {
        if (result.Success)
        {
            if (context.Metadata.TryGetValue(IdempotencyExecutionControl.MetadataKey, out var controlObj) &&
                controlObj is IdempotencyExecutionControl { SuppressSuccessCaching: true })
            {
                return;
            }

            await _store.StoreSuccessAsync(
                idempotencyKey,
                result.Data,
                _policy.SuccessTtl,
                cancellationToken).ConfigureAwait(false);

            _logger.LogDebug(
                "Stored successful result for message {MessageId} with TTL {SuccessTtl}",
                message.MessageId,
                _policy.SuccessTtl);
        }
        else if (_policy.CacheFailures &&
                 result.Exception != null &&
                 !IdempotencyFailureClassifier.IsNonCacheable(result.Exception) &&
                 _policy.IsIdempotentFailure(result.Exception))
        {
            await _store.StoreFailureAsync(
                idempotencyKey,
                result.Exception,
                _policy.FailureTtl,
                cancellationToken).ConfigureAwait(false);

            _logger.LogWarning(
                "Stored idempotent failure for message {MessageId} with TTL {FailureTtl}: {ExceptionType}",
                message.MessageId,
                _policy.FailureTtl,
                result.Exception.GetType().Name);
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
