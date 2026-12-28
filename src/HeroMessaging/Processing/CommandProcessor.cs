using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HeroMessaging.Abstractions.Commands;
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
/// Zero-allocation command processor using SemaphoreSlim for serialization.
/// Eliminates TaskCompletionSource and async lambda allocations.
/// </summary>
/// <remarks>
/// When an <see cref="IIdempotencyStore"/> and an <see cref="IIdempotencyPolicy"/> are registered (for example by
/// <c>WithIdempotency()</c>), commands without a response are deduplicated per handler with keys
/// <c>{configured key}:handler:{handler type}</c>: a redelivered command is not handled again, a cached idempotent
/// failure is rethrown, and transient failures and cancellations are not cached. Commands with a response are
/// deduplicated the same way and a redelivery returns the cached response; a response read back from a durable store
/// as JSON is converted to the response type with the registered <see cref="IJsonSerializer"/>.
/// </remarks>
public class CommandProcessor : ICommandProcessor, IProcessor, IAsyncDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CommandProcessor> _logger;
    private readonly TimeProvider _timeProvider;
    private const string CommandInvocationKey = "HeroMessaging.CommandProcessor.CommandInvocation";
    private const string ResponseInvocationKey = "HeroMessaging.CommandProcessor.ResponseInvocation";
    private readonly SemaphoreSlim _processingLock = new(1, 1);
    private readonly ProcessorMetricsCollector _metrics;
    private readonly IdempotencyDecorator? _idempotency;
    private readonly IdempotencyDecorator? _responseIdempotency;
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

    public CommandProcessor(IServiceProvider serviceProvider, ILogger<CommandProcessor>? logger = null, TimeProvider? timeProvider = null)
#if NETCOREAPP3_0_OR_GREATER
        : this(serviceProvider, !RuntimeFeature.IsDynamicCodeSupported, logger, timeProvider)
    {
    }

    internal CommandProcessor(IServiceProvider serviceProvider, bool useGeneratedDispatch, ILogger<CommandProcessor>? logger = null, TimeProvider? timeProvider = null)
#endif
    {
        _serviceProvider = serviceProvider;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandProcessor>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
#if NETCOREAPP3_0_OR_GREATER
        _useGeneratedDispatch = useGeneratedDispatch;
#endif
        _metrics = new ProcessorMetricsCollector(_timeProvider);
        _idempotency = CreateIdempotency(serviceProvider, _timeProvider, CommandHandlerStep.Instance);
        _responseIdempotency = _idempotency is null
            ? null
            : CreateIdempotency(serviceProvider, _timeProvider, ResponseCommandHandlerStep.Instance);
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
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                if (_useGeneratedDispatch)
                {
                    // Resolve before waiting to preserve handler lifetime and failure ordering.
                    (handler, handlerType, generatedInvoker) = ResolveGeneratedCommandHandler(command);
                }
                else
                {
                    var invoker = CommandHandlerInvokerCache.Get(command.GetType());
                    handler = _serviceProvider.GetService(invoker.HandlerType)
                        ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
                    handlerType = invoker.HandlerType;
                    dynamicInvoker = invoker.Invoke;
                }
            }
            else
            {
                // NativeAOT trims the RuntimeFeature.IsDynamicCodeSupported branch above so CommandHandlerInvokerCache stays unreachable.
                (handler, handlerType, generatedInvoker) = ResolveGeneratedCommandHandler(command);
            }
#else
            var invoker = CommandHandlerInvokerCache.Get(command.GetType());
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
            _processingLock.Release();
        }
    }

    private async Task SendSlowAsync(ICommand command, Type handlerType, object handler,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        CancellationToken cancellationToken)
    {
        await _processingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                await InvokeIdempotentAsync(_idempotency, handler, handlerType, dynamicInvoker, generatedInvoker, command, cancellationToken)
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
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker = null;
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker = null;
        try
        {
#if NETCOREAPP3_0_OR_GREATER
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                if (_useGeneratedDispatch)
                {
                    // Resolve before waiting to preserve handler lifetime and failure ordering.
                    (handler, handlerType, generatedInvoker) = ResolveGeneratedResponseCommandHandler<TResponse>(command);
                }
                else
                {
                    var invoker = CommandHandlerInvokerCache.GetResponse<TResponse>(command.GetType());
                    handler = _serviceProvider.GetService(invoker.HandlerType)
                        ?? throw new InvalidOperationException($"No handler found for command type {command.GetType().Name}");
                    handlerType = invoker.HandlerType;
                    dynamicInvoker = invoker.Invoke;
                }
            }
            else
            {
                // NativeAOT trims the RuntimeFeature.IsDynamicCodeSupported branch above so CommandHandlerInvokerCache stays unreachable.
                (handler, handlerType, generatedInvoker) = ResolveGeneratedResponseCommandHandler<TResponse>(command);
            }
#else
            var invoker = CommandHandlerInvokerCache.GetResponse<TResponse>(command.GetType());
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
            _processingLock.Release();
        }
    }

    private async Task<TResponse> SendSlowAsync<TResponse>(ICommand<TResponse> command, object handler,
        Type handlerType,
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker,
        CancellationToken cancellationToken)
    {
        await _processingLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startTime = _timeProvider.GetTimestamp();
            var result = _responseIdempotency is null
                ? await InvokeResponseCommand(handler, command, dynamicInvoker, generatedInvoker, cancellationToken).ConfigureAwait(false)
                : await InvokeIdempotentAsync(_responseIdempotency, handler, handlerType, dynamicInvoker, generatedInvoker, command, cancellationToken)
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

    private static Task InvokeCommand(object handler, ICommand command,
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        CancellationToken cancellationToken) =>
        generatedInvoker is not null
            ? generatedInvoker(handler, command, cancellationToken)
            : dynamicInvoker!(handler, command, cancellationToken);

    private static Task<TResponse> InvokeResponseCommand<TResponse>(object handler, ICommand<TResponse> command,
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker,
        CancellationToken cancellationToken) =>
        generatedInvoker is not null
            ? generatedInvoker(handler, command, cancellationToken)
            : dynamicInvoker!(handler, command, cancellationToken);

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
        Func<object, ICommand, CancellationToken, Task>? dynamicInvoker,
        Func<object, object, CancellationToken, Task>? generatedInvoker,
        ICommand command, CancellationToken cancellationToken)
    {
        var context = new ProcessingContext(nameof(CommandProcessor)) { Handler = handler, HandlerType = handlerType }
            .WithMetadata(CommandInvocationKey, new CommandInvocation(handler, dynamicInvoker, generatedInvoker));
        var result = await idempotency.ProcessAsync(command, context, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            ExceptionDispatchInfo.Capture(result.Exception
                ?? new InvalidOperationException(result.Message ?? $"Command {command.GetType().Name} failed")).Throw();
        }
    }

    private async Task<TResponse> InvokeIdempotentAsync<TResponse>(IdempotencyDecorator idempotency, object handler,
        Type handlerType,
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker,
        ICommand<TResponse> command, CancellationToken cancellationToken)
    {
        // The handler itself stays in the context so the idempotency key names the handler type, as for commands
        // without a response; the typed invoker travels in the metadata.
        var context = new ProcessingContext(nameof(CommandProcessor)) { Handler = handler, HandlerType = handlerType }
            .WithMetadata(ResponseInvocationKey, new ResponseInvocation<TResponse>(handler, dynamicInvoker, generatedInvoker));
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
        Func<object, ICommand<TResponse>, CancellationToken, Task<TResponse>>? dynamicInvoker,
        Func<object, object, CancellationToken, Task<TResponse>>? generatedInvoker)
        : IResponseInvocation
    {
        public async Task<object?> InvokeAsync(ICommand command, CancellationToken cancellationToken) =>
            await InvokeResponseCommand(handler, (ICommand<TResponse>)command, dynamicInvoker, generatedInvoker, cancellationToken).ConfigureAwait(false);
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
        _processingLock.Dispose();
        return CompatibilityHelpers.CompletedValueTask;
    }
}
