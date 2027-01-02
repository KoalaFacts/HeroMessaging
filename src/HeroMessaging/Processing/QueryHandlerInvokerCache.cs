using System.Collections.Concurrent;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Queries;

namespace HeroMessaging.Processing;

internal static class QueryHandlerInvokerCache
{
    private static readonly ConcurrentDictionary<(Type, Type), DynamicQueryInvoker> DynamicQueries = new();
    private static readonly MethodInfo CreateQueryMethod = typeof(QueryHandlerInvokerCache)
        .GetMethod(nameof(CreateQueryInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateQueryInvoker)}.");
    private static readonly MethodInfo CreateDynamicQueryMethod = typeof(QueryHandlerInvokerCache)
        .GetMethod(nameof(CreateDynamicQueryInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateDynamicQueryInvoker)}.");

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic query handler dispatch uses MakeGenericType/MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic query handler dispatch uses MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static QueryInvoker<TResponse> Get<TResponse>(Type queryType) =>
        QueryCache<TResponse>.Invokers.TryGetValue(queryType, out var cached)
            ? cached
            : QueryCache<TResponse>.Invokers.GetOrAdd(queryType, static type =>
            {
                var handlerType = typeof(IQueryHandler<,>).MakeGenericType(type, typeof(TResponse));
                var invoke = (Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>>)(CreateQueryMethod
                    .MakeGenericMethod(type, typeof(TResponse)).Invoke(null, null)
                    ?? throw new InvalidOperationException($"Failed to create query invoker for {type.FullName}."));
                return new QueryInvoker<TResponse>(handlerType, invoke);
            });

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic query handler dispatch uses MakeGenericType/MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic query handler dispatch uses MakeGenericMethod. Use QueryProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static DynamicQueryInvoker GetDynamic(Type queryType, Type responseType) =>
        DynamicQueries.TryGetValue((queryType, responseType), out var cached)
            ? cached
            : DynamicQueries.GetOrAdd((queryType, responseType), static key =>
            {
                var handlerType = typeof(IQueryHandler<,>).MakeGenericType(key.Item1, key.Item2);
                var invoke = (Func<object, object, CancellationToken, Task>)(CreateDynamicQueryMethod
                    .MakeGenericMethod(key.Item1, key.Item2).Invoke(null, null)
                    ?? throw new InvalidOperationException($"Failed to create dynamic query invoker for {key.Item1.FullName}."));
                return new DynamicQueryInvoker(handlerType, invoke);
            });

    private static Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>> CreateQueryInvoker<TQuery, TResponse>()
        where TQuery : IQuery<TResponse> =>
        static (handler, query, cancellationToken) =>
            ((IQueryHandler<TQuery, TResponse>)handler).HandleAsync((TQuery)query, cancellationToken);

    private static Func<object, object, CancellationToken, Task> CreateDynamicQueryInvoker<TQuery, TResponse>()
        where TQuery : IQuery<TResponse> =>
        static (handler, query, cancellationToken) =>
            ((IQueryHandler<TQuery, TResponse>)handler).HandleAsync((TQuery)query, cancellationToken);

    private static class QueryCache<TResponse>
    {
        public static readonly ConcurrentDictionary<Type, QueryInvoker<TResponse>> Invokers = new();
    }

    internal sealed record QueryInvoker<TResponse>(
        Type HandlerType,
        Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>> Invoke);

    internal sealed record DynamicQueryInvoker(
        Type HandlerType,
        Func<object, object, CancellationToken, Task> Invoke);
}
