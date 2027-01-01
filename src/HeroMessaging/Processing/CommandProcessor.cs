using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Runtime.ExceptionServices;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Zero-allocation command processor supporting concurrent execution by default, with opt-in sequential or bounded concurrency.
/// Eliminates TaskCompletionSource and async lambda allocations on synchronous completions.
/// </summary>
/// <remarks>
/// When an <see cref="IIdempotencyStore"/> and an <see cref="IIdempotencyPolicy"/> are registered (for example by
/// <c>WithIdempotency()</c>), commands without a response are deduplicated per handler with keys
/// <c>{configured key}:handler:{handler type}</c>: a redelivered command is not handled again, a cached idempotent
/// failure is rethrown, and transient failures and cancellations are not cached. Commands with a response are
/// deduplicated the same way and a redelivery returns the cached response; a response read back from a durable store
/// as JSON is converted to the response type with the registered <see cref="IJsonSerializer"/>.
/// </remarks>
public class CommandProcessor : ICommandProcessor, IProcessor, ITypedCommandSender, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CommandProcessor> _logger;
    private readonly TimeProvider _timeProvider;
    private const string CommandInvocationKey = "HeroMessaging.CommandProcessor.CommandInvocation";
    private const string ResponseInvocationKey = "HeroMessaging.CommandProcessor.ResponseInvocation";
    private readonly SemaphoreSlim? _processingLock;
    private readonly ProcessorMetricsCollector _metrics;
    private readonly IdempotencyDecorator? _idempotency;
    private readonly IdempotencyDecorator? _responseIdempotency;
    private readonly Func<Type, CommandHandlerInvokerCache.CommandInvoker>? _getDynamicCommandInvoker;
    private readonly Func<Type, Type, CommandHandlerInvokerCache.DynamicResponseInvoker>? _getDynamicResponseInvoker;
    private SingleCommandCache? _lastCommandCache;
#if NETCOREAPP3_0_OR_GREATER
    private readonly bool _useGeneratedDispatch;
#endif
    private volatile bool _isRunning = true;

    /// <summary>
    /// Gets is running.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandProcessor"/> class.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic command handler dispatch uses MakeGenericType/MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic command handler dispatch uses MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public CommandProcessor(
        IServiceProvider serviceProvider,
        ILogger<CommandProcessor>? logger = null,
        TimeProvider? timeProvider = null,
        ProcessingOptions? processingOptions = null)
#if NETCOREAPP3_0_OR_GREATER
        : this(serviceProvider, !RuntimeFeature.IsDynamicCodeSupported, CommandHandlerInvokerCache.Get, CommandHandlerInvokerCache.GetDynamicResponse, logger, timeProvider, processingOptions)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic command handler dispatch uses MakeGenericType/MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic command handler dispatch uses MakeGenericMethod. Use CommandProcessor.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    internal CommandProcessor(
        IServiceProvider serviceProvider,
        bool useGeneratedDispatch,
        ILogger<CommandProcessor>? logger = null,
        TimeProvider? timeProvider = null,
        ProcessingOptions? processingOptions = null)
        : this(serviceProvider, useGeneratedDispatch, CommandHandlerInvokerCache.Get, CommandHandlerInvokerCache.GetDynamicResponse, logger, timeProvider, processingOptions)
    {
    }

    private CommandProcessor(
        IServiceProvider serviceProvider,
        bool useGeneratedDispatch,
        Func<Type, CommandHandlerInvokerCache.CommandInvoker>? getDynamicCommandInvoker,
        Func<Type, Type, CommandHandlerInvokerCache.DynamicResponseInvoker>? getDynamicResponseInvoker,
        ILogger<CommandProcessor>? logger,
        TimeProvider? timeProvider,
        ProcessingOptions? processingOptions)
#else
        : this(serviceProvider, CommandHandlerInvokerCache.Get, CommandHandlerInvokerCache.GetDynamicResponse, logger, timeProvider, processingOptions)
    {
    }

    private CommandProcessor(
        IServiceProvider serviceProvider,
        Func<Type, CommandHandlerInvokerCache.CommandInvoker>? getDynamicCommandInvoker,
        Func<Type, Type, CommandHandlerInvokerCache.DynamicResponseInvoker>? getDynamicResponseInvoker,
        ILogger<CommandProcessor>? logger,
        TimeProvider? timeProvider,
        ProcessingOptions? processingOptions)
#endif
    {
        _serviceProvider = serviceProvider;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandProcessor>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _getDynamicCommandInvoker = getDynamicCommandInvoker;
        _getDynamicResponseInvoker = getDynamicResponseInvoker;
#if NETCOREAPP3_0_OR_GREATER
        _useGeneratedDispatch = useGeneratedDispatch;
#endif
        _processingLock = CreateConcurrencyGate(processingOptions);
        _metrics = new ProcessorMetricsCollector(_timeProvider);
        _idempotency = CreateIdempotency(serviceProvider, _timeProvider, CommandHandlerStep.Instance);
        _responseIdempotency = _idempotency is null
            ? null
            : CreateIdempotency(serviceProvider, _timeProvider, ResponseCommandHandlerStep.Instance);
    }

#if NETCOREAPP3_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="CommandProcessor"/> that dispatches exclusively through generated handlers.
    /// </summary>
    public static CommandProcessor CreateAot(
        IServiceProvider serviceProvider,
        ILogger<CommandProcessor>? logger = null,
        TimeProvider? timeProvider = null,
        ProcessingOptions? processingOptions = null) =>
        new(serviceProvider, useGeneratedDispatch: true, getDynamicCommandInvoker: null, getDynamicResponseInvoker: null, logger, timeProvider, processingOptions);
#endif

    private static SemaphoreSlim? CreateConcurrencyGate(ProcessingOptions? processingOptions)
    {
        if (processingOptions is null)
        {
            return null;
        }

        if (processingOptions.SequentialProcessing)
        {
            return new SemaphoreSlim(1, 1);
        }

        if (processingOptions.CommandMaxConcurrency is int maxConcurrency)
        {
            if (maxConcurrency <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(processingOptions),
                    maxConcurrency,
                    "CommandMaxConcurrency must be greater than zero.");
            }

            return new SemaphoreSlim(maxConcurrency, maxConcurrency);
        }

        return null;
    }

    private CommandHandlerInvokerCache.CommandInvoker GetCommandInvoker(Type commandType)
    {
        var cached = Volatile.Read(ref _lastCommandCache);
        if (cached is not null && cached.CommandType == commandType)
        {
            return cached.Invoker;
        }

        var invoker = _getDynamicCommandInvoker!(commandType);
        Volatile.Write(ref _lastCommandCache, new SingleCommandCache(commandType, invoker));
        return invoker;
    }

    /// <summary>
    /// Executes send async.
    /// </summary>
    public Task SendAsync(ICommand command, CancellationToken cancellationToken = default)
    {
        if (command is null)
        {
            return Task.FromException(new ArgumentNullException(nameof(command)));
        }

        if (!_isRunning)
        {
            return Task.FromException(new ObjectDisposedException(nameof(CommandProcessor)));
        }

        object handler;
        Type handlerType;
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker = null;
        Func<object, object, CancellationToken, Task>? generatedInvoker = null;
        try
        {
#if NETCOREAPP3_0_OR_GREATER
            if (_getDynamicCommandInvoker is not null && !_useGeneratedDispatch && RuntimeFeature.IsDynamicCodeSupported)
            {
                var invoker = GetCommandInvoker(command.GetType());
                handler = _serviceProvider.GetService(invoker.HandlerType)
                    ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
                handlerType = invoker.HandlerType;
                dynamicInvoker = invoker.Invoke;
            }
            else
            {
                // Resolve before waiting to preserve handler lifetime and failure ordering.
                (handler, handlerType, generatedInvoker) = ResolveGeneratedCommandHandler(command);
            }
#else
            var invoker = GetCommandInvoker(command.GetType());
            handler = _serviceProvider.GetService(invoker.HandlerType)
                ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
            handlerType = invoker.HandlerType;
            dynamicInvoker = invoker.Invoke;
#endif
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }

        if (_processingLock is null)
        {
            if (_idempotency is null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled(cancellationToken);
                }

                var startTime = _timeProvider.GetTimestamp();
                Task execution;
                bool ranToCompletion;
                try
                {
                    execution = InvokeCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken);
                    ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
                }
                catch (OperationCanceledException ex)
                {
                    return RethrowAsync(ex);
                }
                catch (Exception ex)
                {
                    _metrics.RecordFailure();
                    _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
                    return Task.FromException(ex);
                }

                if (ranToCompletion)
                {
                    var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                    _metrics.RecordSuccess((long)elapsedMs);
                    return Task.CompletedTask;
                }

                return CompleteWithoutLockAsync(command, execution, startTime);
            }

            return SendIdempotentWithoutLockAsync(command, handlerType, handler, dynamicInvoker, generatedInvoker, cancellationToken);
        }

        if (_idempotency is null && _processingLock.Wait(0))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _processingLock.Release();
                return Task.FromCanceled(cancellationToken);
            }

            var startTime = _timeProvider.GetTimestamp();
            Task execution;
            bool ranToCompletion;
            try
            {
                execution = InvokeCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken);
                ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
            }
            catch (OperationCanceledException ex)
            {
                _processingLock.Release();
                return RethrowAsync(ex);
            }
            catch (Exception ex)
            {
                _metrics.RecordFailure();
                _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
                _processingLock.Release();
                return Task.FromException(ex);
            }

            if (ranToCompletion)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _metrics.RecordSuccess((long)elapsedMs);
                _processingLock.Release();
                return Task.CompletedTask;
            }

            return CompleteAfterLockAsync(command, execution, startTime);
        }

        return SendSlowAsync(command, handlerType, handler, dynamicInvoker, generatedInvoker, cancellationToken);
    }

    /// <inheritdoc />
    public Task SendCommandAsync<TCommand>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        if (command is null)
        {
            return Task.FromException(new ArgumentNullException(nameof(command)));
        }

        if (!_isRunning)
        {
            return Task.FromException(new ObjectDisposedException(nameof(CommandProcessor)));
        }

        if (!typeof(TCommand).IsSealed && command.GetType() != typeof(TCommand))
        {
            return SendAsync(command, cancellationToken);
        }

        ICommandHandler<TCommand> handler;
        try
        {
            handler = _serviceProvider.GetService<ICommandHandler<TCommand>>()
                ?? throw new InvalidOperationException($"No handler found for command type {typeof(TCommand).Name}");
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }

        if (_processingLock is null)
        {
            if (_idempotency is null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled(cancellationToken);
                }

                var startTime = _timeProvider.GetTimestamp();
                Task execution;
                bool ranToCompletion;
                try
                {
                    execution = handler.HandleAsync(command, cancellationToken);
                    ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
                }
                catch (OperationCanceledException ex)
                {
                    return RethrowAsync(ex);
                }
                catch (Exception ex)
                {
                    _metrics.RecordFailure();
                    _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
                    return Task.FromException(ex);
                }

                if (ranToCompletion)
                {
                    var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                    _metrics.RecordSuccess((long)elapsedMs);
                    return Task.CompletedTask;
                }

                return CompleteWithoutLockAsync(command, execution, startTime);
            }

            return SendTypedIdempotentWithoutLockAsync(command, handler, cancellationToken);
        }

        if (_idempotency is null && _processingLock.Wait(0))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _processingLock.Release();
                return Task.FromCanceled(cancellationToken);
            }

            var startTime = _timeProvider.GetTimestamp();
            Task execution;
            bool ranToCompletion;
            try
            {
                execution = handler.HandleAsync(command, cancellationToken);
                ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
            }
            catch (OperationCanceledException ex)
            {
                _processingLock.Release();
                return RethrowAsync(ex);
            }
            catch (Exception ex)
            {
                _metrics.RecordFailure();
                _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
                _processingLock.Release();
                return Task.FromException(ex);
            }

            if (ranToCompletion)
            {
                var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                _metrics.RecordSuccess((long)elapsedMs);
                _processingLock.Release();
                return Task.CompletedTask;
            }

            return CompleteAfterLockAsync(command, execution, startTime);
        }

        return SendTypedSlowAsync(command, handler, cancellationToken);
    }

    private async Task CompleteWithoutLockAsync(ICommand command, Task execution, long startTime)
    {
        try
        {
            await execution.ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
    }

    private async Task CompleteAfterLockAsync(ICommand command, Task execution, long startTime)
    {
        try
        {
            await execution.ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
        finally
        {
            _processingLock!.Release();
        }
    }

    private async Task SendIdempotentWithoutLockAsync(ICommand command, Type handlerType, object handler,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            await InvokeIdempotentAsync(_idempotency!, handler, handlerType,
                new CommandInvocation(handler, dynamicInvoker, generatedInvoker), command, cancellationToken)
                .ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
    }

    private async Task SendTypedIdempotentWithoutLockAsync<TCommand>(TCommand command,
        ICommandHandler<TCommand> handler,
        CancellationToken cancellationToken)
        where TCommand : ICommand
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            await InvokeIdempotentAsync(_idempotency!, handler, typeof(ICommandHandler<TCommand>),
                new TypedCommandInvocation<TCommand>(handler), command, cancellationToken)
                .ConfigureAwait(false);
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
            throw;
        }
    }

    private async Task SendSlowAsync(ICommand command, Type handlerType, object handler,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        CancellationToken cancellationToken)
    {
        await _processingLock!.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            if (_idempotency is null)
            {
                await InvokeCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await InvokeIdempotentAsync(_idempotency, handler, handlerType,
                    new CommandInvocation(handler, dynamicInvoker, generatedInvoker), command, cancellationToken)
                    .ConfigureAwait(false);
            }
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
        finally
        {
            _processingLock.Release();
        }
    }

    private async Task SendTypedSlowAsync<TCommand>(TCommand command,
        ICommandHandler<TCommand> handler,
        CancellationToken cancellationToken)
        where TCommand : ICommand
    {
        await _processingLock!.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            if (_idempotency is null)
            {
                await handler.HandleAsync(command, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await InvokeIdempotentAsync(_idempotency, handler, typeof(ICommandHandler<TCommand>),
                    new TypedCommandInvocation<TCommand>(handler), command, cancellationToken)
                    .ConfigureAwait(false);
            }
            var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;

            _metrics.RecordSuccess((long)elapsedMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.RecordFailure();
            _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
            throw;
        }
        finally
        {
            _processingLock.Release();
        }
    }

    /// <summary>
    /// Executes send async.
    /// </summary>
    public Task<TResponse> SendAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
    {
        if (command is null)
        {
            return Task.FromException<TResponse>(new ArgumentNullException(nameof(command)));
        }

        if (!_isRunning)
        {
            return Task.FromException<TResponse>(new ObjectDisposedException(nameof(CommandProcessor)));
        }

        object handler;
        Type handlerType;
        Func<object, object, CancellationToken, Task>? dynamicInvoker = null;
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker = null;
        try
        {
#if NETCOREAPP3_0_OR_GREATER
            if (_getDynamicResponseInvoker is not null && !_useGeneratedDispatch && RuntimeFeature.IsDynamicCodeSupported)
            {
                var invoker = _getDynamicResponseInvoker(command.GetType(), typeof(TResponse));
                handler = _serviceProvider.GetService(invoker.HandlerType)
                    ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
                handlerType = invoker.HandlerType;
                dynamicInvoker = invoker.Invoke;
            }
            else
            {
                // Resolve before waiting to preserve handler lifetime and failure ordering.
                (handler, handlerType, generatedInvoker) = ResolveGeneratedResponseCommandHandler<TResponse>(command);
            }
#else
            var invoker = _getDynamicResponseInvoker!(command.GetType(), typeof(TResponse));
            handler = _serviceProvider.GetService(invoker.HandlerType)
                ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
            handlerType = invoker.HandlerType;
            dynamicInvoker = invoker.Invoke;
#endif
        }
        catch (Exception ex)
        {
            return Task.FromException<TResponse>(ex);
        }

        if (_processingLock is null)
        {
            if (_responseIdempotency is null)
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
                    execution = InvokeResponseCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken);
                    ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
                }
                catch (OperationCanceledException ex)
                {
                    return RethrowAsync<TResponse>(ex);
                }
                catch (Exception ex)
                {
                    _metrics.RecordFailure();
                    _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
                    return Task.FromException<TResponse>(ex);
                }

                if (ranToCompletion)
                {
                    var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                    _metrics.RecordSuccess((long)elapsedMs);
                    return execution;
                }

                return CompleteWithoutLockAsync(command, execution, startTime);
            }

            return SendResponseIdempotentWithoutLockAsync(command, handler, handlerType,
                new ResponseInvocation<TResponse>(handler, dynamicInvoker, generatedInvoker), cancellationToken);
        }

        if (_responseIdempotency is null && _processingLock.Wait(0))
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
                execution = InvokeResponseCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken);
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
                _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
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

            return CompleteAfterLockAsync(command, execution, startTime);
        }

        return SendSlowAsync(command, handler, handlerType, dynamicInvoker, generatedInvoker, cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResponse> SendCommandAsync<TCommand, TResponse>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : ICommand<TResponse>
    {
        if (command is null)
        {
            return Task.FromException<TResponse>(new ArgumentNullException(nameof(command)));
        }

        if (!_isRunning)
        {
            return Task.FromException<TResponse>(new ObjectDisposedException(nameof(CommandProcessor)));
        }

        if (!typeof(TCommand).IsSealed && command.GetType() != typeof(TCommand))
        {
            return SendAsync<TResponse>(command, cancellationToken);
        }

        ICommandHandler<TCommand, TResponse> handler;
        try
        {
            handler = _serviceProvider.GetService<ICommandHandler<TCommand, TResponse>>()
                ?? throw new InvalidOperationException($"No handler found for command type {typeof(TCommand).Name}");
        }
        catch (Exception ex)
        {
            return Task.FromException<TResponse>(ex);
        }

        if (_processingLock is null)
        {
            if (_responseIdempotency is null)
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
                    execution = handler.HandleAsync(command, cancellationToken);
                    ranToCompletion = execution.Status == TaskStatus.RanToCompletion;
                }
                catch (OperationCanceledException ex)
                {
                    return RethrowAsync<TResponse>(ex);
                }
                catch (Exception ex)
                {
                    _metrics.RecordFailure();
                    _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
                    return Task.FromException<TResponse>(ex);
                }

                if (ranToCompletion)
                {
                    var elapsedMs = _timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
                    _metrics.RecordSuccess((long)elapsedMs);
                    return execution;
                }

                return CompleteWithoutLockAsync(command, execution, startTime);
            }

            return SendResponseIdempotentWithoutLockAsync(command, handler, typeof(ICommandHandler<TCommand, TResponse>),
                new TypedResponseInvocation<TCommand, TResponse>(handler), cancellationToken);
        }

        if (_responseIdempotency is null && _processingLock.Wait(0))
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
                execution = handler.HandleAsync(command, cancellationToken);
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
                _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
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

            return CompleteAfterLockAsync(command, execution, startTime);
        }

        return SendTypedSlowAsync(command, handler, cancellationToken);
    }

    private async Task<TResponse> CompleteWithoutLockAsync<TResponse>(ICommand<TResponse> command,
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
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
    }

    private async Task<TResponse> CompleteAfterLockAsync<TResponse>(ICommand<TResponse> command,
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
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
        finally
        {
            _processingLock!.Release();
        }
    }

    private async Task<TResponse> SendResponseIdempotentWithoutLockAsync<TResponse>(ICommand<TResponse> command,
        object handler, Type handlerType, IResponseInvocation invocation, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = await InvokeIdempotentAsync(_responseIdempotency!, handler, handlerType,
                invocation, command, cancellationToken).ConfigureAwait(false);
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
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
    }

    private async Task<TResponse> SendSlowAsync<TResponse>(ICommand<TResponse> command, object handler,
        Type handlerType,
        Func<object, object, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker,
        CancellationToken cancellationToken)
    {
        await _processingLock!.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = _responseIdempotency is null
                ? await InvokeResponseCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken).ConfigureAwait(false)
                : await InvokeIdempotentAsync(_responseIdempotency, handler, handlerType,
                    new ResponseInvocation<TResponse>(handler, dynamicInvoker, generatedInvoker), command, cancellationToken)
                    .ConfigureAwait(false);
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
            _logger.LogError(ex, "Error processing command {CommandType}", command.GetType().Name);
            throw;
        }
        finally
        {
            _processingLock.Release();
        }
    }

    private async Task<TResponse> SendTypedSlowAsync<TCommand, TResponse>(TCommand command,
        ICommandHandler<TCommand, TResponse> handler,
        CancellationToken cancellationToken)
        where TCommand : ICommand<TResponse>
    {
        await _processingLock!.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = _responseIdempotency is null
                ? await handler.HandleAsync(command, cancellationToken).ConfigureAwait(false)
                : await InvokeIdempotentAsync(_responseIdempotency, handler, typeof(ICommandHandler<TCommand, TResponse>),
                    new TypedResponseInvocation<TCommand, TResponse>(handler), command, cancellationToken)
                    .ConfigureAwait(false);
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
            _logger.LogError(ex, "Error processing command {CommandType}", typeof(TCommand).Name);
            throw;
        }
        finally
        {
            _processingLock.Release();
        }
    }

    private static Task InvokeCommand(object handler, ICommand command,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        CancellationToken cancellationToken) =>
        generatedInvoker is not null
            ? generatedInvoker(handler, command, cancellationToken)
            : dynamicInvoker!(handler, command, cancellationToken);

    private static Task<TResponse> InvokeResponseCommand<TResponse>(object handler, ICommand<TResponse> command,
        Func<object, object, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker,
        CancellationToken cancellationToken) =>
        generatedInvoker is not null
            ? generatedInvoker(handler, command, cancellationToken)
            : (Task<TResponse>)dynamicInvoker!(handler, command, cancellationToken);

#if NETCOREAPP3_0_OR_GREATER
    private (object Handler, Type HandlerType, Func<object, object, CancellationToken, Task> Invoke) ResolveGeneratedCommandHandler(ICommand command)
    {
        if (_serviceProvider is IKeyedServiceProvider keyedProvider &&
            keyedProvider.GetKeyedService(
                typeof(Tuple<object, Type, Func<object, object, CancellationToken, Task>>),
                (typeof(ICommandHandler<>), command.GetType())) is Tuple<object, Type, Func<object, object, CancellationToken, Task>> generated)
        {
            return (generated.Item1, generated.Item2, generated.Item3);
        }

        throw new InvalidOperationException($"No generated handler found for command type {command.GetType().Name}. Use AddGeneratedHandlers for NativeAOT command dispatch.");
    }

    private (object Handler, Type HandlerType, Func<object, object, CancellationToken, Task<TResponse>> Invoke) ResolveGeneratedResponseCommandHandler<TResponse>(ICommand<TResponse> command)
    {
        if (_serviceProvider is IKeyedServiceProvider keyedProvider &&
            keyedProvider.GetKeyedService(
                typeof(Tuple<object, Type, Func<object, object, CancellationToken, Task<TResponse>>>),
                (typeof(ICommandHandler<,>), command.GetType())) is Tuple<object, Type, Func<object, object, CancellationToken, Task<TResponse>>> generated)
        {
            return (generated.Item1, generated.Item2, generated.Item3);
        }

        throw new InvalidOperationException($"No generated handler found for command type {command.GetType().Name}. Use AddGeneratedHandlers for NativeAOT command dispatch.");
    }
#endif

    private static async Task RethrowAsync(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private static async Task<TResponse> RethrowAsync<TResponse>(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(exception).Throw();
        throw new InvalidOperationException("Unreachable.");
    }

    private static IdempotencyDecorator? CreateIdempotency(IServiceProvider serviceProvider, TimeProvider timeProvider,
        IMessageProcessor handlerStep)
    {
        var store = serviceProvider.GetService<IIdempotencyStore>();
        var policy = serviceProvider.GetService<IIdempotencyPolicy>();
        if (store is null || policy is null)
        {
            return null;
        }

        var logger = serviceProvider.GetService<ILogger<IdempotencyDecorator>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyDecorator>.Instance;
        return new IdempotencyDecorator(handlerStep, new CommitDeferredIdempotencyStore(store),
            new HandlerScopedIdempotencyPolicy(policy),
            logger, timeProvider);
    }

    private static async Task InvokeIdempotentAsync(IdempotencyDecorator idempotency, object handler, Type handlerType,
        ICommandInvocation invocation, ICommand command, CancellationToken cancellationToken)
    {
        var context = new ProcessingContext(nameof(CommandProcessor)) { Handler = handler, HandlerType = handlerType }
            .WithMetadata(CommandInvocationKey, invocation);
        var result = await idempotency.ProcessAsync(command, context, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            ExceptionDispatchInfo.Capture(result.Exception
                ?? new InvalidOperationException(result.Message ?? $"Command {command.GetType().Name} failed")).Throw();
        }
    }

    private async Task<TResponse> InvokeIdempotentAsync<TResponse>(IdempotencyDecorator idempotency, object handler,
        Type handlerType, IResponseInvocation invocation, ICommand<TResponse> command, CancellationToken cancellationToken)
    {
        // The handler itself stays in the context so the idempotency key names the handler type, as for commands
        // without a response; the typed invoker travels in the metadata.
        var context = new ProcessingContext(nameof(CommandProcessor)) { Handler = handler, HandlerType = handlerType }
            .WithMetadata(ResponseInvocationKey, invocation);
        var result = await idempotency.ProcessAsync(command, context, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            ExceptionDispatchInfo.Capture(result.Exception
                ?? new InvalidOperationException(result.Message ?? $"Command {command.GetType().Name} failed")).Throw();
        }

        return ConvertResponse<TResponse>(result.Data, command);
    }

    private TResponse ConvertResponse<TResponse>(object? data, ICommand<TResponse> command) =>
        CachedResponseConverter.Convert<TResponse>(data, _serviceProvider, "command", command);

    private sealed class SingleCommandCache(Type commandType, CommandHandlerInvokerCache.CommandInvoker invoker)
    {
        public Type CommandType { get; } = commandType;
        public CommandHandlerInvokerCache.CommandInvoker Invoker { get; } = invoker;
    }

    /// <summary>The handler and its invoker for one command without a response.</summary>
    private interface ICommandInvocation
    {
        Task InvokeAsync(ICommand command, CancellationToken cancellationToken);
    }

    private sealed class CommandInvocation(object handler,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker) : ICommandInvocation
    {
        public Task InvokeAsync(ICommand command, CancellationToken cancellationToken) =>
            InvokeCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken);
    }

    private sealed class TypedCommandInvocation<TCommand>(ICommandHandler<TCommand> handler) : ICommandInvocation
        where TCommand : ICommand
    {
        public Task InvokeAsync(ICommand command, CancellationToken cancellationToken) =>
            handler.HandleAsync((TCommand)command, cancellationToken);
    }

    /// <summary>
    /// Runs the command handler for the idempotency decorator. Handler failures become a failed result so the
    /// decorator can classify and cache them; cancellation propagates so it is never cached.
    /// </summary>
    private sealed class CommandHandlerStep : IMessageProcessor
    {
        public static readonly CommandHandlerStep Instance = new();

        public async ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                await context.GetMetadataReference<ICommandInvocation>(CommandInvocationKey)!
                    .InvokeAsync((ICommand)message, cancellationToken).ConfigureAwait(false);
                return ProcessingResult.Successful();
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

    /// <summary>The handler and its typed invoker for one command with a response.</summary>
    private interface IResponseInvocation
    {
        Task<object?> InvokeAsync(ICommand command, CancellationToken cancellationToken);
    }

    private sealed class ResponseInvocation<TResponse>(object handler,
        Func<object, object, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker)
        : IResponseInvocation
    {
        public async Task<object?> InvokeAsync(ICommand command, CancellationToken cancellationToken) =>
            await InvokeResponseCommand(handler, (ICommand<TResponse>)command, dynamicInvoker, generatedInvoker, cancellationToken).ConfigureAwait(false);
    }

    private sealed class TypedResponseInvocation<TCommand, TResponse>(ICommandHandler<TCommand, TResponse> handler)
        : IResponseInvocation
        where TCommand : ICommand<TResponse>
    {
        public async Task<object?> InvokeAsync(ICommand command, CancellationToken cancellationToken) =>
            await handler.HandleAsync((TCommand)command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a command handler that returns a response for the idempotency decorator; the response becomes the
    /// result's data so the decorator caches it. Failures and cancellation are handled as for
    /// <see cref="CommandHandlerStep"/>.
    /// </summary>
    private sealed class ResponseCommandHandlerStep : IMessageProcessor
    {
        public static readonly ResponseCommandHandlerStep Instance = new();

        public async ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await context.GetMetadataReference<IResponseInvocation>(ResponseInvocationKey)!
                    .InvokeAsync((ICommand)message, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Executes get metrics.
    /// </summary>
    public IProcessorMetrics GetMetrics() => _metrics.GetMetrics();

    /// <summary>
    /// Disposes the command processor.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _isRunning = false;
        _processingLock?.Dispose();
        return CompatibilityHelpers.CompletedValueTask;
    }
}
