using System.Collections.Concurrent;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class ProcessorConcurrencyAndTypedDispatchTests
{
    private const int WarmupIterations = 100;
    private const int MeasuredIterations = 1000;

    [Fact]
    public async Task QueryProcessor_ConcurrentQueries_ExecuteInParallel()
    {
        var ct = TestContext.Current.CancellationToken;
        const int parallelism = 4;
        var entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<BarrierQuery, int>>(new BarrierQueryHandler(async (_, token) =>
            {
                if (Interlocked.Increment(ref entered) == parallelism)
                    allEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                return 42;
            }))
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);

        var tasks = Enumerable.Range(0, parallelism)
            .Select(_ => processor.SendAsync(new BarrierQuery(), ct))
            .ToArray();

        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        release.TrySetResult();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.All(results, r => Assert.Equal(42, r));
        Assert.Equal(parallelism, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task QueryProcessor_SendQueryAsync_ZeroAllocationsOnSyncSuccess()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<SealedQuery, string>, SealedQueryHandler>()
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);
        var query = new SealedQuery("ping");

        for (var i = 0; i < WarmupIterations; i++)
            _ = await processor.SendQueryAsync<SealedQuery, string>(query, CancellationToken.None);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendQueryAsync<SealedQuery, string>(query, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(WarmupIterations + MeasuredIterations, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task QueryProcessor_SendQueryAsync_PolymorphicDerivedQuery_DispatchesToDerivedHandler()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<BaseQuery, string>, BaseQueryHandler>()
            .AddSingleton<IQueryHandler<DerivedQuery, string>, DerivedQueryHandler>()
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);

        BaseQuery derived = new DerivedQuery();
        var result = await processor.SendQueryAsync<BaseQuery, string>(derived, ct);

        Assert.Equal("derived", result);
    }

    [Fact]
    public async Task QueryProcessor_SendQueryAsync_WithIdempotency_DeduplicatesAndMatchesQueryTypeKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        var store = new RecordingIdempotencyStore(new InMemoryIdempotencyStore(TimeProvider.System));
        await using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<SealedQuery, string>>(new CallbackSealedQueryHandler((q, _) =>
            {
                var n = Interlocked.Increment(ref calls);
                return Task.FromResult($"{q.Value}:{n}");
            }))
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy())
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);

        var query = new SealedQuery("q1");
        Assert.Equal("q1:1", await processor.SendQueryAsync<SealedQuery, string>(query, ct));
        Assert.Equal("q1:1", await processor.SendQueryAsync<SealedQuery, string>(query, ct));
        Assert.Equal(1, calls);
        Assert.Contains(store.StoredKeys, k => k == $"idempotency:{query.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(SealedQuery))}");
    }

    [Fact]
    public async Task CommandProcessor_DefaultConfiguration_ExecutesCommandsConcurrently()
    {
        var ct = TestContext.Current.CancellationToken;
        const int parallelism = 4;
        var entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<BarrierCommand>>(new BarrierCommandHandler(async (_, token) =>
            {
                if (Interlocked.Increment(ref entered) == parallelism)
                    allEntered.TrySetResult();
                await release.Task.WaitAsync(token);
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        var tasks = Enumerable.Range(0, parallelism)
            .Select(_ => processor.SendAsync(new BarrierCommand(), ct))
            .ToArray();

        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        release.TrySetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(parallelism, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task CommandProcessor_SequentialProcessingTrue_SerializesCommands()
    {
        var ct = TestContext.Current.CancellationToken;
        var active = 0;
        var maxActive = 0;
        var options = new ProcessingOptions { SequentialProcessing = true };

        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<BarrierCommand>>(new BarrierCommandHandler(async (_, token) =>
            {
                var current = Interlocked.Increment(ref active);
                UpdateMax(ref maxActive, current);
                await Task.Delay(15, token);
                Interlocked.Decrement(ref active);
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider, processingOptions: options);

        var tasks = Enumerable.Range(0, 6)
            .Select(_ => processor.SendAsync(new BarrierCommand(), ct))
            .ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, maxActive);
        Assert.Equal(6, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task CommandProcessor_CommandMaxConcurrency_BoundsParallelExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var active = 0;
        var maxActive = 0;
        var twoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new ProcessingOptions { SequentialProcessing = false, CommandMaxConcurrency = 2 };

        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<BarrierCommand>>(new BarrierCommandHandler(async (_, token) =>
            {
                var current = Interlocked.Increment(ref active);
                UpdateMax(ref maxActive, current);
                if (current == 2)
                    twoEntered.TrySetResult();
                await release.Task.WaitAsync(token);
                Interlocked.Decrement(ref active);
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider, processingOptions: options);

        var tasks = Enumerable.Range(0, 6)
            .Select(_ => processor.SendAsync(new BarrierCommand(), ct))
            .ToArray();

        await twoEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(25, ct);
        Assert.Equal(2, Volatile.Read(ref active));
        release.TrySetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(2, maxActive);
        Assert.Equal(6, processor.GetMetrics().ProcessedCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CommandProcessor_InvalidCommandMaxConcurrency_ThrowsArgumentOutOfRangeException(int value)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var options = new ProcessingOptions { SequentialProcessing = false, CommandMaxConcurrency = value };

        Assert.Throws<ArgumentOutOfRangeException>(() => new CommandProcessor(provider, processingOptions: options));
    }

    [Fact]
    public async Task CommandProcessor_SendCommandAsync_ZeroAllocationsOnSyncSuccess()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<SealedCommand>, SealedCommandHandler>()
            .AddSingleton<ICommandHandler<SealedResponseCommand, string>, SealedResponseCommandHandler>()
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);
        var voidCommand = new SealedCommand();
        var responseCommand = new SealedResponseCommand("ok");

        for (var i = 0; i < WarmupIterations; i++)
        {
            await processor.SendCommandAsync(voidCommand, CancellationToken.None);
            _ = await processor.SendCommandAsync<SealedResponseCommand, string>(responseCommand, CancellationToken.None);
        }

        var beforeVoid = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendCommandAsync(voidCommand, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocatedVoid = GC.GetAllocatedBytesForCurrentThread() - beforeVoid;

        var beforeResponse = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendCommandAsync<SealedResponseCommand, string>(responseCommand, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocatedResponse = GC.GetAllocatedBytesForCurrentThread() - beforeResponse;

        Assert.Equal(0, allocatedVoid);
        Assert.Equal(0, allocatedResponse);
        Assert.Equal((WarmupIterations + MeasuredIterations) * 2, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task CommandProcessor_SendCommandAsync_PolymorphicDerivedCommand_DispatchesToDerivedHandler()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new ConcurrentQueue<string>();
        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<BaseCommand>>(new BaseCommandHandler(_ => { calls.Enqueue("base"); return Task.CompletedTask; }))
            .AddSingleton<ICommandHandler<DerivedCommand>>(new DerivedCommandHandler(_ => { calls.Enqueue("derived"); return Task.CompletedTask; }))
            .AddSingleton<ICommandHandler<BaseResponseCommand, string>>(new BaseResponseCommandHandler((_, _) => Task.FromResult("base")))
            .AddSingleton<ICommandHandler<DerivedResponseCommand, string>>(new DerivedResponseCommandHandler((_, _) => Task.FromResult("derived")))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        BaseCommand derived = new DerivedCommand();
        await processor.SendCommandAsync(derived, ct);
        Assert.Equal(["derived"], [.. calls]);

        BaseResponseCommand derivedResp = new DerivedResponseCommand();
        Assert.Equal("derived", await processor.SendCommandAsync<BaseResponseCommand, string>(derivedResp, ct));
    }

    [Fact]
    public async Task CommandProcessor_SendCommandAsync_WithIdempotency_DeduplicatesAndMatchesHandlerKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var voidCalls = 0;
        var respCalls = 0;
        var store = new RecordingIdempotencyStore(new InMemoryIdempotencyStore(TimeProvider.System));
        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<SealedCommand>>(new CallbackSealedCommandHandler(_ =>
            {
                Interlocked.Increment(ref voidCalls);
                return Task.CompletedTask;
            }))
            .AddSingleton<ICommandHandler<SealedResponseCommand, string>>(new CallbackSealedResponseCommandHandler((cmd, _) =>
            {
                var n = Interlocked.Increment(ref respCalls);
                return Task.FromResult($"{cmd.Value}:{n}");
            }))
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy())
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        var voidCmd = new SealedCommand();
        await processor.SendCommandAsync(voidCmd, ct);
        await processor.SendCommandAsync(voidCmd, ct);
        Assert.Equal(1, voidCalls);

        var respCmd = new SealedResponseCommand("idem");
        Assert.Equal("idem:1", await processor.SendCommandAsync<SealedResponseCommand, string>(respCmd, ct));
        Assert.Equal("idem:1", await processor.SendCommandAsync<SealedResponseCommand, string>(respCmd, ct));
        Assert.Equal(1, respCalls);

        Assert.Contains(store.StoredKeys, k => k == $"idempotency:{voidCmd.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(CallbackSealedCommandHandler))}");
        Assert.Contains(store.StoredKeys, k => k == $"idempotency:{respCmd.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(CallbackSealedResponseCommandHandler))}");
    }

    [Fact]
    public async Task HeroMessagingService_TypedDispatchExtensions_TrackMetricsAndDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection()
            .AddSingleton<ICommandHandler<SealedCommand>, SealedCommandHandler>()
            .AddSingleton<ICommandHandler<SealedResponseCommand, string>, SealedResponseCommandHandler>()
            .AddSingleton<IQueryHandler<SealedQuery, string>, SealedQueryHandler>();
        services.AddHeroMessaging(builder => builder.WithMediator().WithEventBus());

        await using var provider = services.BuildServiceProvider();
        var messaging = provider.GetRequiredService<IHeroMessaging>();

        await messaging.SendCommandAsync(new SealedCommand(), ct);
        Assert.Equal("ok", await messaging.SendCommandAsync<SealedResponseCommand, string>(new SealedResponseCommand("resp"), ct));
        Assert.Equal("ping", await messaging.SendQueryAsync<SealedQuery, string>(new SealedQuery("query"), ct));

        var metrics = messaging.GetMetrics();
        Assert.Equal(2, metrics.CommandsSent);
        Assert.Equal(1, metrics.QueriesSent);
    }

    [Fact]
    public async Task EventBus_SingleArgumentConstructor_ResolvesUnambiguouslyAndDiInjectsOptionsWithoutLogging()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new EventBusOptions { MaxDegreeOfParallelism = 1, BoundedCapacity = 16, MaxPooledEnvelopes = 4 };
        await using var provider = new ServiceCollection()
            .AddSingleton(options)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();

        await using var directBus = new EventBus(provider);
        Assert.True(directBus.IsRunning);

        var bus = ActivatorUtilities.CreateInstance<EventBus>(provider);
        await using (bus)
        {
            Assert.True(bus.IsRunning);
        }

        await Task.CompletedTask.WaitAsync(ct);
    }

    private static void UpdateMax(ref int target, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (value <= current || Interlocked.CompareExchange(ref target, value, current) == current)
                return;
        }
    }

    private abstract class MessageBase
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class BarrierQuery : MessageBase, IQuery<int>;
    private sealed class SealedQuery(string value) : MessageBase, IQuery<string> { public string Value { get; } = value; }
    private class BaseQuery : MessageBase, IQuery<string>;
    private sealed class DerivedQuery : BaseQuery;

    private sealed class BarrierCommand : MessageBase, ICommand;
    private sealed class SealedCommand : MessageBase, ICommand;
    private sealed class SealedResponseCommand(string value) : MessageBase, ICommand<string> { public string Value { get; } = value; }
    private class BaseCommand : MessageBase, ICommand;
    private sealed class DerivedCommand : BaseCommand;
    private class BaseResponseCommand : MessageBase, ICommand<string>;
    private sealed class DerivedResponseCommand : BaseResponseCommand;

    private sealed class BarrierQueryHandler(Func<BarrierQuery, CancellationToken, Task<int>> run) : IQueryHandler<BarrierQuery, int>
    {
        public Task<int> HandleAsync(BarrierQuery query, CancellationToken cancellationToken = default) => run(query, cancellationToken);
    }

    private sealed class SealedQueryHandler : IQueryHandler<SealedQuery, string>
    {
        private static readonly Task<string> CachedResult = Task.FromResult("ping");
        public Task<string> HandleAsync(SealedQuery query, CancellationToken cancellationToken = default) => CachedResult;
    }

    private sealed class BaseQueryHandler : IQueryHandler<BaseQuery, string>
    {
        public Task<string> HandleAsync(BaseQuery query, CancellationToken cancellationToken = default) => Task.FromResult("base");
    }

    private sealed class DerivedQueryHandler : IQueryHandler<DerivedQuery, string>
    {
        public Task<string> HandleAsync(DerivedQuery query, CancellationToken cancellationToken = default) => Task.FromResult("derived");
    }

    private sealed class BarrierCommandHandler(Func<BarrierCommand, CancellationToken, Task> run) : ICommandHandler<BarrierCommand>
    {
        public Task HandleAsync(BarrierCommand command, CancellationToken cancellationToken = default) => run(command, cancellationToken);
    }

    private sealed class SealedCommandHandler : ICommandHandler<SealedCommand>
    {
        public Task HandleAsync(SealedCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SealedResponseCommandHandler : ICommandHandler<SealedResponseCommand, string>
    {
        private static readonly Task<string> CachedResult = Task.FromResult("ok");
        public Task<string> HandleAsync(SealedResponseCommand command, CancellationToken cancellationToken = default) => CachedResult;
    }

    private sealed class BaseCommandHandler(Func<BaseCommand, Task> run) : ICommandHandler<BaseCommand>
    {
        public Task HandleAsync(BaseCommand command, CancellationToken cancellationToken = default) => run(command);
    }

    private sealed class DerivedCommandHandler(Func<DerivedCommand, Task> run) : ICommandHandler<DerivedCommand>
    {
        public Task HandleAsync(DerivedCommand command, CancellationToken cancellationToken = default) => run(command);
    }

    private sealed class CallbackSealedCommandHandler(Func<SealedCommand, Task> run) : ICommandHandler<SealedCommand>
    {
        public Task HandleAsync(SealedCommand command, CancellationToken cancellationToken = default) => run(command);
    }

    private sealed class BaseResponseCommandHandler(Func<BaseResponseCommand, CancellationToken, Task<string>> run) : ICommandHandler<BaseResponseCommand, string>
    {
        public Task<string> HandleAsync(BaseResponseCommand command, CancellationToken cancellationToken = default) => run(command, cancellationToken);
    }

    private sealed class DerivedResponseCommandHandler(Func<DerivedResponseCommand, CancellationToken, Task<string>> run) : ICommandHandler<DerivedResponseCommand, string>
    {
        public Task<string> HandleAsync(DerivedResponseCommand command, CancellationToken cancellationToken = default) => run(command, cancellationToken);
    }

    private sealed class CallbackSealedResponseCommandHandler(Func<SealedResponseCommand, CancellationToken, Task<string>> run) : ICommandHandler<SealedResponseCommand, string>
    {
        public Task<string> HandleAsync(SealedResponseCommand command, CancellationToken cancellationToken = default) => run(command, cancellationToken);
    }

    private sealed class CallbackSealedQueryHandler(Func<SealedQuery, CancellationToken, Task<string>> run) : IQueryHandler<SealedQuery, string>
    {
        public Task<string> HandleAsync(SealedQuery query, CancellationToken cancellationToken = default) => run(query, cancellationToken);
    }

    private sealed class RecordingIdempotencyStore(IIdempotencyStore inner) : IIdempotencyStore
    {
        public ConcurrentQueue<string> StoredKeys { get; } = new();
        public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.GetAsync(idempotencyKey, cancellationToken);
        public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            StoredKeys.Enqueue(idempotencyKey);
            return inner.StoreSuccessAsync(idempotencyKey, result, ttl, cancellationToken);
        }
        public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            StoredKeys.Enqueue(idempotencyKey);
            return inner.StoreFailureAsync(idempotencyKey, exception, ttl, cancellationToken);
        }
        public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(idempotencyKey, cancellationToken);
        public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) =>
            inner.CleanupExpiredAsync(cancellationToken);
    }
}
