using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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
/// Zero-allocation query processor using SemaphoreSlim for serialization.
/// Eliminates TaskCompletionSource and async lambda allocations.
/// </summary>
/// <remarks>
/// When an <see cref="IIdempotencyStore"/> and an <see cref="IIdempotencyPolicy"/> are registered (for example by
/// <c>WithIdempotency()</c>), queries are deduplicated by message with keys <c>{configured key}:handler:{query type}</c>
/// (one handler serves a query type, and the query type is known on JIT and NativeAOT alike): a redelivered query
/// returns the cached response without running the handler, a cached idempotent failure is rethrown, and transient
/// failures and cancellations are not cached. A response read back from a durable store as JSON is converted to the
/// response type with the registered <see cref="IJsonSerializer"/>.
/// </remarks>
public class QueryProcessor : IQueryProcessor, IProcessor, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<QueryProcessor> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _processingLock = new(1, 1);
    private readonly ProcessorMetricsCollector _metrics;
    private readonly IdempotencyDecorator? _idempotency;
    private const string QueryInvocationKey = "HeroMessaging.QueryProcessor.Invocation";
    private volatile bool _isRunning = true;
    /// <summary>
    /// Gets is running.
    /// </summary>

    public bool IsRunning => _isRunning;
    /// <summary>
    /// Initializes a new instance of the <see cref="QueryProcessor"/> class.
    /// </summary>

    public QueryProcessor(IServiceProvider serviceProvider, ILogger<QueryProcessor>? logger = null, TimeProvider? timeProvider = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<QueryProcessor>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _metrics = new ProcessorMetricsCollector(_timeProvider);
        _idempotency = CreateIdempotency(serviceProvider, _timeProvider);
    }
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
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker = null;
        Func<object, CancellationToken, Task<TResponse>>? generated = null;
        try
        {
#if NETCOREAPP3_0_OR_GREATER
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                // Preserve the existing manual-registration path on JIT runtimes with cached typed delegates.
                (handler, dynamicInvoker) = ResolveDynamicHandler(query);
            }
            else
            {
                // Resolve before waiting to preserve handler lifetime and failure ordering.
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

        if (_idempotency is null && _processingLock.Wait(0))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _processingLock.Release();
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
                _processingLock.Release();
                return RethrowAsync<TResponse>(ex);
            }
            catch (Exception ex)
            {
                _metrics.RecordFailure();
                _logger.LogError(ex, "Error processing query {QueryType}", query.GetType().Name);
                _processingLock.Release();
                return Task.FromException<TResponse>(ex);
            }

            if (ranToCompletion)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _metrics.RecordSuccess((long)elapsedMs);
                _processingLock.Release();
                return execution;
            }

            return CompleteAfterLockAsync(query, execution, startTime);
        }

        return SendSlowAsync(query, handler, dynamicInvoker, generated, cancellationToken);
    }

    private async Task<TResponse> CompleteAfterLockAsync<TResponse>(IQuery<TResponse> query,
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
        finally
        {
            _processingLock.Release();
        }
    }

    private async Task<TResponse> SendSlowAsync<TResponse>(IQuery<TResponse> query, object? handler,
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated, CancellationToken cancellationToken)
    {
        await _processingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = _idempotency is null
                ? await Invoke(query, handler, dynamicInvoker, generated, cancellationToken).ConfigureAwait(false)
                : await InvokeIdempotentAsync(query, handler, dynamicInvoker, generated, cancellationToken).ConfigureAwait(false);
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
        finally
        {
            _processingLock.Release();
        }
    }

    private static async Task<TResponse> RethrowAsync<TResponse>(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(exception).Throw();
        throw new InvalidOperationException("Unreachable.");
    }

    private static Task<TResponse> Invoke<TResponse>(IQuery<TResponse> query, object? handler,
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated, CancellationToken cancellationToken) =>
        generated is not null
            ? generated(query, cancellationToken)
            : dynamicInvoker!(handler!, query, cancellationToken);

    private async Task<TResponse> InvokeIdempotentAsync<TResponse>(IQuery<TResponse> query, object? handler,
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated, CancellationToken cancellationToken)
    {
        // The query itself is the context's handler so the key names the query type on both dispatch paths.
        var context = new ProcessingContext(nameof(QueryProcessor)) { Handler = query }
            .WithMetadata(QueryInvocationKey, new QueryInvocation<TResponse>(handler, dynamicInvoker, generated));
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
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, CancellationToken, Task<TResponse>>? generated) : IQueryInvocation
    {
        public async Task<object?> InvokeAsync(IMessage query, CancellationToken cancellationToken) =>
            await Invoke((IQuery<TResponse>)query, handler, dynamicInvoker, generated, cancellationToken).ConfigureAwait(false);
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

    private (object Handler, Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>> Invoke) ResolveDynamicHandler<TResponse>(IQuery<TResponse> query)
    {
        var invoker = QueryHandlerInvokerCache.Get<TResponse>(query.GetType());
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
        _processingLock.Dispose();
        return CompatibilityHelpers.CompletedValueTask;
    }
}
