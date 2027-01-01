#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Zero-allocation concurrent query processor.
/// Eliminates lock contention, TaskCompletionSource, and async lambda allocations on synchronous completions.
/// </summary>
/// <remarks>
/// When an <see cref="IIdempotencyStore"/> and an <see cref="IIdempotencyPolicy"/> are registered (for example by
/// <c>WithIdempotency()</c>), queries are deduplicated by message with keys <c>{configured key}:handler:{query type}</c>
/// (one handler serves a query type, and the query type is known on JIT and NativeAOT alike): a redelivered query
/// returns the cached response without running the handler, a cached idempotent failure is rethrown, and transient
/// failures and cancellations are not cached. A response read back from a durable store as JSON is converted to the
/// response type with the registered <see cref="IJsonSerializer"/>.
/// </remarks>
public class QueryProcessor : IQueryProcessor, IProcessor, ITypedQuerySender, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<QueryProcessor> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ProcessorMetricsCollector _metrics;
    private readonly IdempotencyDecorator? _idempotency;
    private readonly Func<Type, Type, QueryHandlerInvokerCache.DynamicQueryInvoker>? _getDynamicQueryInvoker;
    private const string QueryInvocationKey = "HeroMessaging.QueryProcessor.Invocation";
    private volatile bool _isRunning = true;

    /// <summary>
    /// Gets is running.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueryProcessor"/> class with dynamic JIT query dispatch.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic query handler dispatch uses MakeGenericType/MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic query handler dispatch uses MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public QueryProcessor(IServiceProvider serviceProvider, ILogger<QueryProcessor>? logger = null, TimeProvider? timeProvider = null)
        : this(serviceProvider, QueryHandlerInvokerCache.GetDynamic, logger, timeProvider)
    {
    }

    private QueryProcessor(
        IServiceProvider serviceProvider,
        Func<Type, Type, QueryHandlerInvokerCache.DynamicQueryInvoker>? getDynamicQueryInvoker,
        ILogger<QueryProcessor>? logger,
        TimeProvider? timeProvider)
    {
        _serviceProvider = serviceProvider;
        _getDynamicQueryInvoker = getDynamicQueryInvoker;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<QueryProcessor>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _metrics = new ProcessorMetricsCollector(_timeProvider);
        _idempotency = CreateIdempotency(serviceProvider, _timeProvider);
    }

#if NETCOREAPP3_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="QueryProcessor"/> that dispatches exclusively through generated handlers.
    /// </summary>
    public static QueryProcessor CreateAot(IServiceProvider serviceProvider, ILogger<QueryProcessor>? logger = null, TimeProvider? timeProvider = null) =>
        new(serviceProvider, getDynamicQueryInvoker: null, logger, timeProvider);
#endif

    /// <summary>
    /// Executes send async.
    /// </summary>
    public Task<TResponse> SendAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
    {
        if (query is null)
        {
            return Task.FromException<TResponse>(new ArgumentNullException(nameof(query)));
        }

        if (!_isRunning)
        {
            return Task.FromException<TResponse>(new ObjectDisposedException(nameof(QueryProcessor)));
        }

        object? handler = null;
        Func<object, object, CancellationToken, Task>? dynamicInvoker = null;
        Func<object, CancellationToken, Task<TResponse>>? generated = null;
        try
        {
#if NETCOREAPP3_0_OR_GREATER
            if (_getDynamicQueryInvoker is not null && RuntimeFeature.IsDynamicCodeSupported)
            {
                // Preserve the existing manual-registration path on JIT runtimes with cached typed delegates.
                (handler, dynamicInvoker) = ResolveDynamicHandler(query);
            }
            else
            {
                // Resolve before checking cancellation to preserve handler lifetime and failure ordering.
                generated = ResolveGeneratedHandler(query);
            }
#else
            (handler, dynamicInvoker) = ResolveDynamicHandler(query);
#endif
        }
        catch (Exception ex)
        {
            return Task.FromException<TResponse>(ex);
        }

        if (_idempotency is null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<TResponse>(cancellationToken);
            }

            var startTime = _timeProvider.GetTimestamp();
            Task<TResponse> execution;
            bool ranToCompletion;
            try
            {
                execution = Invoke(query, handler, dynamicInvoker, generated, cancellationToken);
                ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
            }
            catch (OperationCanceledException ex)
            {
                return RethrowAsync<TResponse>(ex);
            }
            catch (Exception ex)
            {
                _metrics.RecordFailure();
                _logger.LogError(ex, "Error processing query {QueryType}", query.GetType().Name);
                return Task.FromException<TResponse>(ex);
            }

            if (ranToCompletion)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _metrics.RecordSuccess((long)elapsedMs);
                return execution;
            }

            return CompleteAsync(query, execution, startTime);
        }

        return SendIdempotentAsync(query, new QueryInvocation<TResponse>(handler, dynamicInvoker, generated), cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResponse> SendQueryAsync<TQuery, TResponse>(TQuery query, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResponse>
    {
        if (query is null)
        {
            return Task.FromException<TResponse>(new ArgumentNullException(nameof(query)));
        }

        if (!_isRunning)
        {
            return Task.FromException<TResponse>(new ObjectDisposedException(nameof(QueryProcessor)));
        }

        if (!typeof(TQuery).IsSealed && query.GetType() != typeof(TQuery))
        {
            return SendAsync<TResponse>(query, cancellationToken);
        }

        IQueryHandler<TQuery, TResponse> handler;
        try
        {
            handler = _serviceProvider.GetService<IQueryHandler<TQuery, TResponse>>()
                ?? throw new InvalidOperationException($"No handler found for query type {typeof(TQuery).Name}");
        }
        catch (Exception ex)
        {
            return Task.FromException<TResponse>(ex);
        }

        if (_idempotency is null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<TResponse>(cancellationToken);
            }

            var startTime = _timeProvider.GetTimestamp();
            Task<TResponse> execution;
            bool ranToCompletion;
            try
            {
                execution = handler.HandleAsync(query, cancellationToken);
                ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
            }
            catch (OperationCanceledException ex)
            {
                return RethrowAsync<TResponse>(ex);
            }
            catch (Exception ex)
            {
                _metrics.RecordFailure();
                _logger.LogError(ex, "Error processing query {QueryType}", typeof(TQuery).Name);
                return Task.FromException<TResponse>(ex);
            }

            if (ranToCompletion)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _metrics.RecordSuccess((long)elapsedMs);
                return execution;
            }

            return CompleteAsync(query, execution, startTime);
        }

        return SendIdempotentAsync(query, new TypedQueryInvocation<TQuery, TResponse>(handler), cancellationToken);
    }

    private async Task<TResponse> CompleteAsync<TResponse>(IQuery<TResponse> query,
        Task<TResponse> execution, long startTime)
    {
        try
        {
            var result = await execution.ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _metrics.RecordSuccess((long)elapsedMs);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing query {QueryType}", query.GetType().Name);
            throw;
        }
    }

    private async Task<TResponse> SendIdempotentAsync<TResponse>(IQuery<TResponse> query,
        IQueryInvocation invocation, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = await InvokeIdempotentAsync(query, invocation, cancellationToken).ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

            _metrics.RecordSuccess((long)elapsedMs);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing query {QueryType}", query.GetType().Name);
            throw;
        }
    }

    private static async Task<TResponse> RethrowAsync<TResponse>(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(exception).Throw();
        throw new InvalidOperationException("Unreachable.");
    }

    private static Task<TResponse> Invoke<TResponse>(IQuery<TResponse> query, object? handler,
        Func<object, object, CancellationToken, Task>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated, CancellationToken cancellationToken) =>
        generated is not null
            ? generated(query, cancellationToken)
            : (Task<TResponse>)dynamicInvoker!(handler!, query, cancellationToken);

    private async Task<TResponse> InvokeIdempotentAsync<TResponse>(IQuery<TResponse> query,
        IQueryInvocation invocation, CancellationToken cancellationToken)
    {
        // The query itself is the context's handler so the key names the query type on both dispatch paths.
        var context = new ProcessingContext(nameof(QueryProcessor)) { Handler = query }
            .WithMetadata(QueryInvocationKey, invocation);
        var result = await _idempotency!.ProcessAsync(query, context, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            ExceptionDispatchInfo.Capture(result.Exception
                ?? new InvalidOperationException(result.Message ?? $"Query {query.GetType().Name} failed")).Throw();
        }

        return CachedResponseConverter.Convert<TResponse>(result.Data, _serviceProvider, "query", query);
    }

    private static IdempotencyDecorator? CreateIdempotency(IServiceProvider serviceProvider, TimeProvider timeProvider)
    {
        var store = serviceProvider.GetService<IIdempotencyStore>();
        var policy = serviceProvider.GetService<IIdempotencyPolicy>();
        if (store is null || policy is null)
        {
            return null;
        }

        var logger = serviceProvider.GetService<ILogger<IdempotencyDecorator>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyDecorator>.Instance;
        return new IdempotencyDecorator(QueryHandlerStep.Instance, new CommitDeferredIdempotencyStore(store),
            new HandlerScopedIdempotencyPolicy(policy), logger, timeProvider);
    }

    /// <summary>The resolved handler of one query, invoked by <see cref="QueryHandlerStep"/>.</summary>
    private interface IQueryInvocation
    {
        Task<object?> InvokeAsync(IMessage query, CancellationToken cancellationToken);
    }

    private sealed class QueryInvocation<TResponse>(object? handler,
        Func<object, object, CancellationToken, Task>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated) : IQueryInvocation
    {
        public async Task<object?> InvokeAsync(IMessage query, CancellationToken cancellationToken) =>
            await Invoke((IQuery<TResponse>)query, handler, dynamicInvoker, generated, cancellationToken).ConfigureAwait(false);
    }

    private sealed class TypedQueryInvocation<TQuery, TResponse>(IQueryHandler<TQuery, TResponse> handler) : IQueryInvocation
        where TQuery : IQuery<TResponse>
    {
        public async Task<object?> InvokeAsync(IMessage query, CancellationToken cancellationToken) =>
            await handler.HandleAsync((TQuery)query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the query handler for the idempotency decorator; the response becomes the result's data so the decorator
    /// caches it. Handler failures become a failed result so the decorator can classify them; cancellation propagates
    /// so it is never cached.
    /// </summary>
    private sealed class QueryHandlerStep : IMessageProcessor
    {
        public static readonly QueryHandlerStep Instance = new();

        public async ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await context.GetMetadataReference<IQueryInvocation>(QueryInvocationKey)!
                    .InvokeAsync(message, cancellationToken).ConfigureAwait(false);
                return ProcessingResult.Successful(data: response);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
            {
                return ProcessingResult.Failed(ex);
            }
        }
    }

#if NETCOREAPP3_0_OR_GREATER
    private Func<object, CancellationToken, Task<TResponse>> ResolveGeneratedHandler<TResponse>(IQuery<TResponse> query)
    {
        if (_serviceProvider is IKeyedServiceProvider keyedProvider &&
            keyedProvider.GetKeyedService(typeof(Func<object, CancellationToken, Task<TResponse>>),
                (typeof(IQueryHandler<,>), query.GetType())) is Func<object, CancellationToken, Task<TResponse>> generated)
        {
            return generated;
        }

        throw new InvalidOperationException($"No generated handler found for query type {query.GetType().Name}. Use AddGeneratedHandlers for NativeAOT query dispatch.");
    }
#endif

    private (object Handler, Func<object, object, CancellationToken, Task> Invoke) ResolveDynamicHandler<TResponse>(IQuery<TResponse> query)
    {
        var invoker = _getDynamicQueryInvoker!(query.GetType(), typeof(TResponse));
        var handler = _serviceProvider.GetService(invoker.HandlerType)
            ?? throw new InvalidOperationException($"No handler found for query type {query.GetType().Name}");
        return (handler, invoker.Invoke);
    }

    /// <summary>
    /// Executes get metrics.
    /// </summary>
    public IQueryProcessorMetrics GetMetrics() => _metrics.GetQueryMetrics();

    /// <summary>
    /// Disposes the query processor.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _isRunning = false;
        return CompatibilityHelpers.CompletedValueTask;
    }
}
