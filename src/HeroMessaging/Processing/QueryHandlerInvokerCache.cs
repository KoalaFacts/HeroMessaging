using System.Collections.Concurrent;
using System.Reflection;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Queries;

namespace HeroMessaging.Processing;

internal static class QueryHandlerInvokerCache
{
    private static readonly MethodInfo CreateQueryMethod = typeof(QueryHandlerInvokerCache)
        .GetMethod(nameof(CreateQueryInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateQueryInvoker)}.");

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

    private static Func<object, IQuery<TResponse>, CancellationToken, Task<TResponse>> CreateQueryInvoker<TQuery, TResponse>()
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
}
