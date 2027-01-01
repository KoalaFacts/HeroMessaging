using System.Collections.Concurrent;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Handlers;

namespace HeroMessaging.Processing;

internal static class CommandHandlerInvokerCache
{
    private static readonly ConcurrentDictionary<Type, CommandInvoker> Commands = new();
    private static readonly ConcurrentDictionary<(Type, Type), DynamicResponseInvoker> DynamicResponses = new();
    private static readonly MethodInfo CreateCommandMethod = typeof(CommandHandlerInvokerCache)
        .GetMethod(nameof(CreateCommandInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateCommandInvoker)}.");
    private static readonly MethodInfo CreateResponseMethod = typeof(CommandHandlerInvokerCache)
        .GetMethod(nameof(CreateResponseInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateResponseInvoker)}.");
    private static readonly MethodInfo CreateDynamicResponseMethod = typeof(CommandHandlerInvokerCache)
        .GetMethod(nameof(CreateDynamicResponseInvoker), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"Missing {nameof(CreateDynamicResponseInvoker)}.");

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic command handler dispatch uses MakeGenericType/MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic command handler dispatch uses MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static CommandInvoker Get(Type commandType) =>
        Commands.TryGetValue(commandType, out var cached)
            ? cached
            : Commands.GetOrAdd(commandType, static type =>
            {
                var handlerType = typeof(ICommandHandler<>).MakeGenericType(type);
                var invoke = (Func<object, ICommand, CancellationToken, Task>)(CreateCommandMethod
                    .MakeGenericMethod(type).Invoke(null, null)
                    ?? throw new InvalidOperationException($"Failed to create invoker for {type.FullName}."));
                return new CommandInvoker(handlerType, invoke);
            });

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic command handler dispatch uses MakeGenericType/MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic command handler dispatch uses MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static ResponseInvoker<TResponse> GetResponse<TResponse>(Type commandType) =>
        ResponseCache<TResponse>.Invokers.TryGetValue(commandType, out var cached)
            ? cached
            : ResponseCache<TResponse>.Invokers.GetOrAdd(commandType, static type =>
            {
                var handlerType = typeof(ICommandHandler<,>).MakeGenericType(type, typeof(TResponse));
                var invoke = (Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>)(CreateResponseMethod
                    .MakeGenericMethod(type, typeof(TResponse)).Invoke(null, null)
                    ?? throw new InvalidOperationException($"Failed to create response invoker for {type.FullName}."));
                return new ResponseInvoker<TResponse>(handlerType, invoke);
            });

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic command handler dispatch uses MakeGenericType/MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic command handler dispatch uses MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static DynamicResponseInvoker GetDynamicResponse(Type commandType, Type responseType) =>
        DynamicResponses.TryGetValue((commandType, responseType), out var cached)
            ? cached
            : DynamicResponses.GetOrAdd((commandType, responseType), static key =>
            {
                var handlerType = typeof(ICommandHandler<,>).MakeGenericType(key.Item1, key.Item2);
                var invoke = (Func<object, object, CancellationToken, Task>)(CreateDynamicResponseMethod
                    .MakeGenericMethod(key.Item1, key.Item2).Invoke(null, null)
                    ?? throw new InvalidOperationException($"Failed to create dynamic response invoker for {key.Item1.FullName}."));
                return new DynamicResponseInvoker(handlerType, invoke);
            });

    private static Func<object, ICommand, CancellationToken, Task> CreateCommandInvoker<TCommand>()
        where TCommand : ICommand =>
        static (handler, command, cancellationToken) =>
            ((ICommandHandler<TCommand>)handler).HandleAsync((TCommand)command, cancellationToken);

    private static Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>> CreateResponseInvoker<TCommand, TResponse>()
        where TCommand : ICommand<TResponse> =>
        static (handler, command, cancellationToken) =>
            ((ICommandHandler<TCommand, TResponse>)handler).HandleAsync((TCommand)command, cancellationToken);

    private static Func<object, object, CancellationToken, Task> CreateDynamicResponseInvoker<TCommand, TResponse>()
        where TCommand : ICommand<TResponse> =>
        static (handler, command, cancellationToken) =>
            ((ICommandHandler<TCommand, TResponse>)handler).HandleAsync((TCommand)command, cancellationToken);

    private static class ResponseCache<TResponse>
    {
        public static readonly ConcurrentDictionary<Type, ResponseInvoker<TResponse>> Invokers = new();
    }

    internal sealed record CommandInvoker(Type HandlerType, Func<object, ICommand, CancellationToken, Task> Invoke);

    internal sealed record ResponseInvoker<TResponse>(
        Type HandlerType,
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>> Invoke);

    internal sealed record DynamicResponseInvoker(
        Type HandlerType,
        Func<object, object, CancellationToken, Task> Invoke);
}
