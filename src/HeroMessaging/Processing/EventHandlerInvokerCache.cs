using System.Collections.Concurrent;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;

namespace HeroMessaging.Processing;

internal static class EventHandlerInvokerCache
{
    private static readonly ConcurrentDictionary<Type, Func<object, IEvent, CancellationToken, Task>> Invokers = new();
    private static readonly MethodInfo CreateMethod = typeof(EventHandlerInvokerCache)
        .GetMethod(nameof(CreateInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateInvoker)}.");

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic event handler dispatch uses MakeGenericMethod. Use EventBus.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static Func<object, IEvent, CancellationToken, Task> Get(Type eventType) =>
        Invokers.GetOrAdd(eventType, static type =>
            (Func<object, IEvent, CancellationToken, Task>)(CreateMethod.MakeGenericMethod(type).Invoke(null, null)
                ?? throw new InvalidOperationException($"Failed to create event invoker for {type.FullName}.")));

    private static Func<object, IEvent, CancellationToken, Task> CreateInvoker<TEvent>()
        where TEvent : IEvent =>
        static (handler, message, cancellationToken) =>
            ((IEventHandler<TEvent>)handler).HandleAsync((TEvent)message, cancellationToken);
}
