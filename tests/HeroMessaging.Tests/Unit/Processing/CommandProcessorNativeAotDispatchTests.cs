using System.Reflection;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class CommandProcessorNativeAotDispatchTests
{
    private sealed record VoidCommand : ICommand
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed record StringCommand(string Value) : ICommand<string>
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed record IntCommand(int Value) : ICommand<int>
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class VoidHandler(Func<VoidCommand, CancellationToken, Task> execute) : ICommandHandler<VoidCommand>, IDisposable
    {
        public int Disposals { get; private set; }
        public Task HandleAsync(VoidCommand command, CancellationToken cancellationToken = default) => execute(command, cancellationToken);
        public void Dispose() => Disposals++;
    }

    private sealed class StringHandler(Func<StringCommand, CancellationToken, Task<string>> execute) : ICommandHandler<StringCommand, string>, IDisposable
    {
        public int Disposals { get; private set; }
        public Task<string> HandleAsync(StringCommand command, CancellationToken cancellationToken = default) => execute(command, cancellationToken);
        public void Dispose() => Disposals++;
    }

    private sealed class IntHandler(int delta) : ICommandHandler<IntCommand, int>
    {
        public Task<int> HandleAsync(IntCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(command.Value + delta);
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

    private static IServiceCollection AddGeneratedCommandRegistrations(IServiceCollection services)
    {
        services.AddKeyedTransient<Tuple<object, Type, Func<object, object, CancellationToken, Task>>>(
            (typeof(ICommandHandler<>), typeof(VoidCommand)), static (provider, _) =>
            {
                var handler = provider.GetService<ICommandHandler<VoidCommand>>()
                    ?? throw new InvalidOperationException($"No handler found for command type {nameof(VoidCommand)}");
                return Tuple.Create<object, Type, Func<object, object, CancellationToken, Task>>(
                    handler, typeof(ICommandHandler<VoidCommand>),
                    static (h, message, token) => ((ICommandHandler<VoidCommand>)h).HandleAsync((VoidCommand)message, token));
            });

        services.AddKeyedTransient<Tuple<object, Type, Func<object, object, CancellationToken, Task<string>>>>(
            (typeof(ICommandHandler<,>), typeof(StringCommand)), static (provider, _) =>
            {
                var handler = provider.GetService<ICommandHandler<StringCommand, string>>()
                    ?? throw new InvalidOperationException($"No handler found for command type {nameof(StringCommand)}");
                return Tuple.Create<object, Type, Func<object, object, CancellationToken, Task<string>>>(
                    handler, typeof(ICommandHandler<StringCommand, string>),
                    static (h, message, token) => ((ICommandHandler<StringCommand, string>)h).HandleAsync((StringCommand)message, token));
            });

        services.AddKeyedTransient<Tuple<object, Type, Func<object, object, CancellationToken, Task<int>>>>(
            (typeof(ICommandHandler<,>), typeof(IntCommand)), static (provider, _) =>
            {
                var handler = provider.GetService<ICommandHandler<IntCommand, int>>()
                    ?? throw new InvalidOperationException($"No handler found for command type {nameof(IntCommand)}");
                return Tuple.Create<object, Type, Func<object, object, CancellationToken, Task<int>>>(
                    handler, typeof(ICommandHandler<IntCommand, int>),
                    static (h, message, token) => ((ICommandHandler<IntCommand, int>)h).HandleAsync((IntCommand)message, token));
            });

        return services;
    }

    [Fact]
    public async Task GeneratedDispatch_ExecutesVoidAndResponseCommands_AndUpdatesMetrics()
    {
        var ct = TestContext.Current.CancellationToken;
        var voidCalls = 0;
        var services = AddGeneratedCommandRegistrations(new ServiceCollection())
            .AddSingleton<ICommandHandler<VoidCommand>>(new VoidHandler((_, _) => { voidCalls++; return Task.CompletedTask; }))
            .AddSingleton<ICommandHandler<StringCommand, string>>(new StringHandler((cmd, _) => Task.FromResult(cmd.Value.ToUpperInvariant())))
            .AddSingleton<ICommandHandler<IntCommand, int>>(new IntHandler(10));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var processor = new CommandProcessor(provider, useGeneratedDispatch: true);

        await processor.SendAsync(new VoidCommand(), ct);
        Assert.Equal("HELLO", await processor.SendAsync(new StringCommand("hello"), ct));
        Assert.Equal(52, await processor.SendAsync(new IntCommand(42), ct));
        Assert.Equal(1, voidCalls);
        Assert.Equal(3, processor.GetMetrics().ProcessedCount);
        Assert.Equal(0, processor.GetMetrics().FailedCount);
    }

    [Fact]
    public async Task GeneratedDispatch_PreservesFailureIdentityCancellationAndLockRelease()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new InvalidOperationException("inner");
        var wrapper = new TargetInvocationException("wrapper", inner);
        var attempt = 0;

        var services = AddGeneratedCommandRegistrations(new ServiceCollection())
            .AddSingleton<ICommandHandler<VoidCommand>>(new VoidHandler((_, _) =>
                ++attempt == 1 ? throw wrapper : Task.CompletedTask));

        await using var provider = services.BuildServiceProvider();
        await using var processor = new CommandProcessor(provider, useGeneratedDispatch: true);

        var observed = await Assert.ThrowsAsync<TargetInvocationException>(() => processor.SendAsync(new VoidCommand(), ct));
        Assert.Same(wrapper, observed);
        Assert.Same(inner, observed.InnerException);
        Assert.Equal(1, processor.GetMetrics().FailedCount);

        await processor.SendAsync(new VoidCommand(), ct);
        Assert.Equal(1, processor.GetMetrics().ProcessedCount);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceledTask = processor.SendAsync(new VoidCommand(), cts.Token);
        var canceledEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTask);
        Assert.Equal(cts.Token, canceledEx.CancellationToken);
        Assert.True(canceledTask.IsCanceled);
    }

    [Fact]
    public async Task GeneratedDispatch_MissingHandlerAndNonKeyedProvider_FailExplicitly()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingServices = AddGeneratedCommandRegistrations(new ServiceCollection());
        await using (var provider = missingServices.BuildServiceProvider())
        await using (var processor = new CommandProcessor(provider, useGeneratedDispatch: true))
        {
            var voidErr = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SendAsync(new VoidCommand(), ct));
            Assert.Equal("No handler found for command type VoidCommand", voidErr.Message);
            var respErr = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SendAsync(new StringCommand("x"), ct));
            Assert.Equal("No handler found for command type StringCommand", respErr.Message);
            Assert.Equal(0, processor.GetMetrics().FailedCount);
        }

        var fullServices = AddGeneratedCommandRegistrations(new ServiceCollection())
            .AddSingleton<ICommandHandler<VoidCommand>>(new VoidHandler((_, _) => Task.CompletedTask))
            .AddSingleton<ICommandHandler<StringCommand, string>>(new StringHandler((cmd, _) => Task.FromResult(cmd.Value)));
        await using (var provider = fullServices.BuildServiceProvider())
        await using (var processor = new CommandProcessor(new PlainProvider(provider), useGeneratedDispatch: true))
        {
            var voidErr = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SendAsync(new VoidCommand(), ct));
            Assert.Contains("AddGeneratedHandlers", voidErr.Message, StringComparison.Ordinal);
            var respErr = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SendAsync(new StringCommand("x"), ct));
            Assert.Contains("AddGeneratedHandlers", respErr.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GeneratedDispatch_RespectsScopedLifetimeAndOverride()
    {
        var ct = TestContext.Current.CancellationToken;
        var instanceCount = 0;
        var services = AddGeneratedCommandRegistrations(new ServiceCollection())
            .AddSingleton<ICommandHandler<StringCommand, string>>(new StringHandler((_, _) => Task.FromResult("first")))
            .AddScoped<ICommandHandler<StringCommand, string>>(_ =>
            {
                instanceCount++;
                return new StringHandler((cmd, _) => Task.FromResult($"override:{cmd.Value}"));
            });

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();
        await using var processor = new CommandProcessor(scope.ServiceProvider, useGeneratedDispatch: true);
        Assert.Equal("override:a", await processor.SendAsync(new StringCommand("a"), ct));
        Assert.Equal("override:b", await processor.SendAsync(new StringCommand("b"), ct));
        Assert.Equal(1, instanceCount);
    }

    [Fact]
    public async Task GeneratedDispatch_WithIdempotency_DeduplicatesAndMatchesConcreteHandlerKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var voidCalls = 0;
        var stringCalls = 0;
        var store = new RecordingIdempotencyStore(new InMemoryIdempotencyStore(TimeProvider.System));
        var services = AddGeneratedCommandRegistrations(new ServiceCollection())
            .AddSingleton<ICommandHandler<VoidCommand>>(new VoidHandler((_, _) => { voidCalls++; return Task.CompletedTask; }))
            .AddSingleton<ICommandHandler<StringCommand, string>>(new StringHandler((cmd, _) =>
            {
                stringCalls++;
                return Task.FromResult($"{cmd.Value}:{stringCalls}");
            }))
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var processor = new CommandProcessor(provider, useGeneratedDispatch: true);

        var voidCmd = new VoidCommand();
        await processor.SendAsync(voidCmd, ct);
        await processor.SendAsync(voidCmd, ct);
        Assert.Equal(1, voidCalls);

        var strCmd = new StringCommand("idem");
        Assert.Equal("idem:1", await processor.SendAsync(strCmd, ct));
        Assert.Equal("idem:1", await processor.SendAsync(strCmd, ct));
        Assert.Equal(1, stringCalls);

        Assert.Contains(store.StoredKeys, key => key == $"idempotency:{voidCmd.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(VoidHandler))}");
        Assert.Contains(store.StoredKeys, key => key == $"idempotency:{strCmd.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(StringHandler))}");
    }
}
