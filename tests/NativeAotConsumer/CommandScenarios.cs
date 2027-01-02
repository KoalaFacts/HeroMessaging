using System.Reflection;
using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HeroMessaging.AotSmoke;

internal static class CommandScenarios
{
    public static async Task RunAsync()
    {
        // 1. Success & metrics (void command + response command)
        var executed = 0;
        using (var provider = Provider(
            new ProbeCommandHandler((_, _) => { executed++; return Task.CompletedTask; }),
            new ProbeResponseCommandHandler((cmd, _) => Task.FromResult(cmd.Value))))
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            await processor.SendAsync(new ProbeCommand("run")).WaitAsync(TimeSpan.FromSeconds(5));
            Require(executed == 1, "void command executed");
            Require(await processor.SendAsync(new ProbeResponseCommand("answer")).WaitAsync(TimeSpan.FromSeconds(5)) == "answer", "response command result");
            Require(processor.GetMetrics().ProcessedCount == 2 && processor.GetMetrics().FailedCount == 0, "success metrics");
        }

        // 2. Sync & async failure identity + metrics + lock release & recovery (void + response)
        foreach (var asynchronous in new[] { false, true })
        {
            var failure = new InvalidOperationException("intentional command failure");
            var calls = 0;
            using var provider = Provider(
                new ProbeCommandHandler((_, _) =>
                {
                    if (++calls > 1) return Task.CompletedTask;
                    if (asynchronous) return Task.FromException(failure);
                    throw failure;
                }),
                new ProbeResponseCommandHandler((_, _) =>
                {
                    if (asynchronous) return Task.FromException<string>(failure);
                    throw failure;
                }));
            await using var processor = CommandProcessor.CreateAot(provider);
            var observed = await Capture(processor.SendAsync(new ProbeCommand("fail")));
            Require(ReferenceEquals(failure, observed), "void command exception object identity");
            Require(processor.GetMetrics().FailedCount == 1 && processor.GetMetrics().ProcessedCount == 0, "void failure metrics");
            await processor.SendAsync(new ProbeCommand("recover")).WaitAsync(TimeSpan.FromSeconds(5));
            Require(calls == 2 && processor.GetMetrics().FailedCount == 1 && processor.GetMetrics().ProcessedCount == 1, "void lock released after failure");

            var responseFailure = await Capture(processor.SendAsync(new ProbeResponseCommand("fail")));
            Require(ReferenceEquals(failure, responseFailure), "response command exception object identity");
            Require(processor.GetMetrics().FailedCount == 2 && processor.GetMetrics().ProcessedCount == 1, "response failure metrics");
        }

        // 3. Sync & async cancellation identity + IsCanceled + 0 failure metrics + recovery
        foreach (var asynchronous in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource();
            var calls = 0;
            using var provider = Provider(
                new ProbeCommandHandler((_, token) =>
                {
                    if (++calls > 1) return Task.CompletedTask;
                    cancellation.Cancel();
                    if (asynchronous) return Task.FromCanceled(token);
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }),
                new ProbeResponseCommandHandler((_, token) =>
                {
                    cancellation.Cancel();
                    if (asynchronous) return Task.FromCanceled<string>(token);
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult("unreachable");
                }));
            await using var processor = CommandProcessor.CreateAot(provider);
            var task = processor.SendAsync(new ProbeCommand("cancel"), cancellation.Token);
            var observed = await Capture(task);
            Require(observed is OperationCanceledException canceled && canceled.CancellationToken == cancellation.Token, "caller cancellation token identity");
            Require(task.IsCanceled && processor.GetMetrics().FailedCount == 0 && processor.GetMetrics().ProcessedCount == 0, "cancellation task status and metrics");
            await processor.SendAsync(new ProbeCommand("next")).WaitAsync(TimeSpan.FromSeconds(5));
            Require(calls == 2 && processor.GetMetrics().FailedCount == 0 && processor.GetMetrics().ProcessedCount == 1, "lock released after cancellation");
        }

        // 4. Handler-owned wrapper identity
        var inner = new InvalidOperationException("handler-owned inner");
        var wrapper = new TargetInvocationException("handler-owned wrapper", inner);
        using (var provider = Provider(
            new ProbeCommandHandler((_, _) => throw wrapper),
            new ProbeResponseCommandHandler((_, _) => throw wrapper)))
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            var observed = await Capture(processor.SendAsync(new ProbeCommand("wrapper")));
            Require(ReferenceEquals(wrapper, observed) && ReferenceEquals(observed.InnerException, inner), "handler-owned wrapper identity");
            Require(processor.GetMetrics().FailedCount == 1, "wrapper failure counted once");
        }

        // 5. Disposed processor rejection
        using (var provider = Provider(
            new ProbeCommandHandler((_, _) => Task.CompletedTask),
            new ProbeResponseCommandHandler((cmd, _) => Task.FromResult(cmd.Value))))
        {
            var processor = CommandProcessor.CreateAot(provider);
            await processor.DisposeAsync();
            Require(!processor.IsRunning && await Capture(processor.SendAsync(new ProbeCommand("disposed"))) is ObjectDisposedException, "disposed processor rejects void command");
            Require(await Capture(processor.SendAsync(new ProbeResponseCommand("disposed"))) is ObjectDisposedException, "disposed processor rejects response command");
        }

        // 6. Value response and distinct commands sharing response type
        using (var provider = Services(
            static (_, _) => Task.CompletedTask,
            static (cmd, _) => Task.FromResult(cmd.Value)).BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            Require(await processor.SendAsync(new ValueCommand()) == 99, "value response");
            Require(await processor.SendAsync(new OtherResponseCommand()) == "other" &&
                await processor.SendAsync(new ProbeResponseCommand("first")) == "first", "command types with shared response stay distinct");
        }

        // 7. Last handler registration wins (override)
        var overrideState = new CommandState();
        using (var provider = Services(static (_, _) => Task.CompletedTask, static (_, _) => Task.FromResult("original"))
            .AddSingleton<ICommandHandler<ProbeResponseCommand, string>>(
                new ProbeResponseCommandHandler(static (_, _) => Task.FromResult("override"), overrideState))
            .BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            Require(await processor.SendAsync(new ProbeResponseCommand("input")) == "override", "last handler registration wins");
        }

        // 8. Scoped handler lifetime and single disposal
        var scopeState = new CommandState();
        var scopedServices = Services(
            static (_, _) => Task.CompletedTask,
            static (cmd, _) => Task.FromResult(cmd.Value),
            scopeState);
        scopedServices.RemoveAll<ICommandHandler<ProbeResponseCommand, string>>();
        scopedServices.AddScoped<ICommandHandler<ProbeResponseCommand, string>, ProbeResponseCommandHandler>();
        await using (var provider = scopedServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using (var scope = provider.CreateAsyncScope())
            {
                await using var processor = CommandProcessor.CreateAot(scope.ServiceProvider);
                Require(await processor.SendAsync(new ProbeResponseCommand("one")) == "one" &&
                    await processor.SendAsync(new ProbeResponseCommand("two")) == "two", "scoped handler results");
                Require(scopeState.Constructions == 1 && scopeState.Disposals == 0, "scope owns shared handler lifetime");
            }
            Require(scopeState.Disposals == 1, "scope disposes handler once");
        }
        Require(scopeState.Disposals == 1, "provider does not double dispose scoped handler");

        // 9. Missing handler error contract
        var missing = Services(static (_, _) => Task.CompletedTask, static (_, _) => Task.FromResult("unused"));
        missing.RemoveAll<ICommandHandler<ProbeCommand>>();
        missing.RemoveAll<ICommandHandler<ProbeResponseCommand, string>>();
        using (var provider = missing.BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            var error = await Capture(processor.SendAsync(new ProbeCommand("missing")));
            Require(error is InvalidOperationException && error.Message == "No handler found for command type ProbeCommand", "missing void handler error contract");
            var responseError = await Capture(processor.SendAsync(new ProbeResponseCommand("missing")));
            Require(responseError is InvalidOperationException && responseError.Message == "No handler found for command type ProbeResponseCommand", "missing response handler error contract");
            Require(processor.GetMetrics().FailedCount == 0, "resolution errors precede processing metrics");
        }

        // 10. Pre-canceled token ordering (void + response commands)
        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        var constructorFailure = new InvalidOperationException("constructor failure");
        using (var provider = Services(
            static (_, _) => Task.CompletedTask,
            static (_, _) => Task.FromResult("unused"),
            new CommandState { ConstructorFailure = constructorFailure }).BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            Require(ReferenceEquals(await Capture(processor.SendAsync(new ProbeCommand("input"), preCanceled.Token)), constructorFailure), "void constructor failure precedes cancellation");
            Require(ReferenceEquals(await Capture(processor.SendAsync(new ProbeResponseCommand("input"), preCanceled.Token)), constructorFailure), "response constructor failure precedes cancellation");
        }
        var voidCanceledState = new CommandState();
        using (var provider = Services(
            static (_, _) => throw new InvalidOperationException("canceled void handler invoked"),
            static (_, _) => Task.FromResult("unused"),
            voidCanceledState).BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            var execution = processor.SendAsync(new ProbeCommand("input"), preCanceled.Token);
            Require(await Capture(execution) is OperationCanceledException error && error.CancellationToken == preCanceled.Token && execution.IsCanceled,
                "pre-canceled void request identity");
            Require(voidCanceledState.Constructions == 1 && voidCanceledState.Calls == 0, "void resolve before cancellation but do not invoke");
        }
        var canceledState = new CommandState();
        using (var provider = Services(
            static (_, _) => Task.CompletedTask,
            static (_, _) => throw new InvalidOperationException("canceled handler invoked"),
            canceledState).BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            var execution = processor.SendAsync(new ProbeResponseCommand("input"), preCanceled.Token);
            Require(await Capture(execution) is OperationCanceledException error && error.CancellationToken == preCanceled.Token && execution.IsCanceled,
                "pre-canceled request identity");
            Require(canceledState.Constructions == 1 && canceledState.Calls == 0, "resolve before cancellation but do not invoke");
        }

        // 11. Custom non-keyed provider fails explicitly on NativeAOT
        using (var provider = Services(
            static (_, _) => Task.CompletedTask,
            static (cmd, _) => Task.FromResult(cmd.Value)).BuildServiceProvider())
        {
            await using var processor = CommandProcessor.CreateAot(new PlainProvider(provider));
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                Require(await processor.SendAsync(new ProbeResponseCommand("plain")) == "plain", "custom non-keyed JIT provider");
            }
            else
            {
                Require(await Capture(processor.SendAsync(new ProbeCommand("plain"))) is InvalidOperationException voidError &&
                    voidError.Message.Contains("AddGeneratedHandlers", StringComparison.Ordinal), "unsupported custom AOT provider fails explicitly for void command");
                Require(await Capture(processor.SendAsync(new ProbeResponseCommand("plain"))) is InvalidOperationException responseError &&
                    responseError.Message.Contains("AddGeneratedHandlers", StringComparison.Ordinal), "unsupported custom AOT provider fails explicitly for response command");
            }
        }

        // 12. Idempotency on NativeAOT for both void and response commands
        var voidCalls = 0;
        var responseCalls = 0;
        var store = new RecordingIdempotencyStore(new InMemoryIdempotencyStore(TimeProvider.System));
        using (var provider = Services(
            (_, _) => { voidCalls++; return Task.CompletedTask; },
            (cmd, _) => { responseCalls++; return Task.FromResult($"{cmd.Value}:{responseCalls}"); })
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy())
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using var processor = CommandProcessor.CreateAot(provider);
            var voidCmd = new ProbeCommand("idem-void");
            await processor.SendAsync(voidCmd).WaitAsync(TimeSpan.FromSeconds(5));
            await processor.SendAsync(voidCmd).WaitAsync(TimeSpan.FromSeconds(5));
            Require(voidCalls == 1, "idempotent void command runs once");

            var responseCmd = new ProbeResponseCommand("idem-resp");
            var first = await processor.SendAsync(responseCmd).WaitAsync(TimeSpan.FromSeconds(5));
            var second = await processor.SendAsync(responseCmd).WaitAsync(TimeSpan.FromSeconds(5));
            Require(responseCalls == 1 && first == "idem-resp:1" && second == "idem-resp:1", "idempotent response command returns cached value");

            Require(store.StoredKeys.Contains($"idempotency:{voidCmd.MessageId}:handler:{typeof(ProbeCommandHandler).Namespace}.{nameof(CommandScenarios)}+{nameof(ProbeCommandHandler)}"),
                "void command idempotency key includes exact MessageId and concrete handler type");
            Require(store.StoredKeys.Contains($"idempotency:{responseCmd.MessageId}:handler:{typeof(ProbeResponseCommandHandler).Namespace}.{nameof(CommandScenarios)}+{nameof(ProbeResponseCommandHandler)}"),
                "response command idempotency key includes exact MessageId and concrete handler type");
        }

        // 13. Monomorphic typed SendCommandAsync & generated DispatchAsync (works even on non-keyed provider!)
        var typedVoidCalls = 0;
        await using (var provider = Services(
            (_, _) => { typedVoidCalls++; return Task.CompletedTask; },
            (cmd, _) => Task.FromResult("typed:" + cmd.Value))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using var processor = CommandProcessor.CreateAot(new PlainProvider(provider));
            await processor.SendCommandAsync(new ProbeCommand("typed-void")).WaitAsync(TimeSpan.FromSeconds(5));
            Require(typedVoidCalls == 1, "typed void command executed on plain provider");
            Require(await processor.SendCommandAsync<ProbeResponseCommand, string>(new ProbeResponseCommand("ok")).WaitAsync(TimeSpan.FromSeconds(5)) == "typed:ok",
                "typed response command executed on plain provider");

            await using var queryProcessor = QueryProcessor.CreateAot(provider);
            await using var eventBus = EventBus.CreateAot(provider);
            HeroMessaging.Abstractions.ICommandSender sender = new HeroMessaging.HeroMessagingService(processor, queryProcessor, eventBus, TimeProvider.System);
            await sender.DispatchAsync(new ProbeCommand("gen-void")).WaitAsync(TimeSpan.FromSeconds(5));
            Require(typedVoidCalls == 2, "generated DispatchAsync void command executed on plain provider");
            Require(await sender.DispatchAsync(new ProbeResponseCommand("gen")).WaitAsync(TimeSpan.FromSeconds(5)) == "typed:gen",
                "generated DispatchAsync response command executed on plain provider");
        }

        Console.WriteLine("COMMAND_SCENARIOS_PASS scenarios=13 success/error/cancellation/wrapper/disposal/value/distinct/override/scope/missing/constructor/precancel/provider/idempotency/typed");
    }

    private static IServiceCollection Services(
        Func<ProbeCommand, CancellationToken, Task> executeVoid,
        Func<ProbeResponseCommand, CancellationToken, Task<string>> executeResponse,
        CommandState? state = null) =>
        new ServiceCollection()
            .AddSingleton(new ProbeState())
            .AddSingleton<HeroMessaging.Abstractions.Storage.IBasicMessageStorage>(new HeroMessaging.Storage.InMemoryMessageStorage(TimeProvider.System))
            .AddSingleton(new QueryScenarios.QueryState())
            .AddSingleton<Func<QueryScenarios.ProbeQuery, CancellationToken, Task<string>>>(static (_, _) => throw new InvalidOperationException("Query scenario is not configured."))
            .AddSingleton(state ?? new CommandState())
            .AddSingleton(executeVoid)
            .AddSingleton(executeResponse)
            .AddGeneratedHandlers();

    private static ServiceProvider Provider(ProbeCommandHandler voidHandler, ProbeResponseCommandHandler responseHandler) =>
        Services(voidHandler.Execute, responseHandler.Execute)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    private static async Task<Exception> Capture(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) { return exception; }
        throw new InvalidOperationException("Expected command failure did not occur.");
    }

    private static void Require(bool condition, string behavior)
    {
        if (!condition) throw new InvalidOperationException("Command behavior failed: " + behavior);
    }

    internal sealed class ProbeCommandHandler(Func<ProbeCommand, CancellationToken, Task> execute, CommandState? state = null) : ICommandHandler<ProbeCommand>, IDisposable
    {
        private readonly CommandState _state = Initialize(state);
        public Func<ProbeCommand, CancellationToken, Task> Execute { get; } = execute;
        public Task HandleAsync(ProbeCommand command, CancellationToken cancellationToken)
        {
            _state.Calls++;
            return Execute(command, cancellationToken);
        }
        public void Dispose() => _state.Disposals++;
        private static CommandState Initialize(CommandState? state)
        {
            state ??= new CommandState();
            if (state.ConstructorFailure is not null) throw state.ConstructorFailure;
            state.Constructions++;
            return state;
        }
    }

    internal sealed class ProbeResponseCommandHandler(Func<ProbeResponseCommand, CancellationToken, Task<string>> execute, CommandState? state = null) : ICommandHandler<ProbeResponseCommand, string>, IDisposable
    {
        private readonly CommandState _state = Initialize(state);
        public Func<ProbeResponseCommand, CancellationToken, Task<string>> Execute { get; } = execute;
        public Task<string> HandleAsync(ProbeResponseCommand command, CancellationToken cancellationToken)
        {
            _state.Calls++;
            return Execute(command, cancellationToken);
        }
        public void Dispose() => _state.Disposals++;
        private static CommandState Initialize(CommandState? state)
        {
            state ??= new CommandState();
            if (state.ConstructorFailure is not null) throw state.ConstructorFailure;
            state.Constructions++;
            return state;
        }
    }

    internal sealed class CommandState
    {
        public int Constructions { get; set; }
        public int Disposals { get; set; }
        public int Calls { get; set; }
        public Exception? ConstructorFailure { get; set; }
    }

    private sealed class PlainProvider(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) => inner.GetService(serviceType);
    }

    private sealed class RecordingIdempotencyStore(IIdempotencyStore inner) : IIdempotencyStore
    {
        public List<string> StoredKeys { get; } = [];
        public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.GetAsync(idempotencyKey, cancellationToken);
        public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            StoredKeys.Add(idempotencyKey);
            return inner.StoreSuccessAsync(idempotencyKey, result, ttl, cancellationToken);
        }
        public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            StoredKeys.Add(idempotencyKey);
            return inner.StoreFailureAsync(idempotencyKey, exception, ttl, cancellationToken);
        }
        public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(idempotencyKey, cancellationToken);
        public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) =>
            inner.CleanupExpiredAsync(cancellationToken);
    }

    internal sealed class ValueCommand : Message, ICommand<int>;
    internal sealed class OtherResponseCommand : Message, ICommand<string>;
    internal sealed class ValueCommandHandler : ICommandHandler<ValueCommand, int>
    {
        public Task<int> HandleAsync(ValueCommand command, CancellationToken cancellationToken) => Task.FromResult(99);
    }
    internal sealed class OtherResponseCommandHandler : ICommandHandler<OtherResponseCommand, string>
    {
        public Task<string> HandleAsync(OtherResponseCommand command, CancellationToken cancellationToken) => Task.FromResult("other");
    }
    internal sealed class ProbeCommand(string value) : Message, ICommand
    {
        public string Value { get; } = value;
    }
    internal sealed class ProbeResponseCommand(string value) : Message, ICommand<string>
    {
        public string Value { get; } = value;
    }
    internal abstract class Message
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }
}
