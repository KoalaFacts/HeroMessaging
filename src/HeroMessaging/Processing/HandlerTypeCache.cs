using System.Collections.Concurrent;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;

namespace HeroMessaging.Processing;

/// <summary>
/// High-performance cache for handler type information to avoid reflection overhead.
/// All methods are thread-safe and lock-free using ConcurrentDictionary.
/// </summary>
internal static class HandlerTypeCache
{
    // Cache for MakeGenericType results
    private static readonly ConcurrentDictionary<Type, Type> EventHandlerTypes = new();
    private static readonly ConcurrentDictionary<Type, Type> CommandHandlerTypes = new();
    private static readonly ConcurrentDictionary<(Type, Type), Type> CommandWithResponseHandlerTypes = new();
    private static readonly ConcurrentDictionary<(Type, Type), Type> QueryHandlerTypes = new();

    /// <summary>
    /// Gets the IEventHandler&lt;T&gt; type for the given event type.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Closing generic handler interfaces at runtime requires dynamic code generation.")]
    [RequiresUnreferencedCode("Closing generic handler interfaces at runtime is not trim-safe.")]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Type GetEventHandlerType(Type eventType)
    {
        return EventHandlerTypes.GetOrAdd(eventType, static t =>
            typeof(IEventHandler<>).MakeGenericType(t));
    }

    /// <summary>
    /// Gets the ICommandHandler&lt;T&gt; type for the given command type.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Closing generic handler interfaces at runtime requires dynamic code generation.")]
    [RequiresUnreferencedCode("Closing generic handler interfaces at runtime is not trim-safe.")]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Type GetCommandHandlerType(Type commandType)
    {
        return CommandHandlerTypes.GetOrAdd(commandType, static t =>
            typeof(ICommandHandler<>).MakeGenericType(t));
    }

    /// <summary>
    /// Gets the ICommandHandler&lt;TCommand, TResponse&gt; type.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Closing generic handler interfaces at runtime requires dynamic code generation.")]
    [RequiresUnreferencedCode("Closing generic handler interfaces at runtime is not trim-safe.")]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Type GetCommandWithResponseHandlerType(Type commandType, Type responseType)
    {
        return CommandWithResponseHandlerTypes.GetOrAdd((commandType, responseType), static key =>
            typeof(ICommandHandler<,>).MakeGenericType(key.Item1, key.Item2));
    }

    /// <summary>
    /// Gets the IQueryHandler&lt;TQuery, TResponse&gt; type.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Closing generic handler interfaces at runtime requires dynamic code generation.")]
    [RequiresUnreferencedCode("Closing generic handler interfaces at runtime is not trim-safe.")]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Type GetQueryHandlerType(Type queryType, Type responseType)
    {
        return QueryHandlerTypes.GetOrAdd((queryType, responseType), static key =>
            typeof(IQueryHandler<,>).MakeGenericType(key.Item1, key.Item2));
    }
}
