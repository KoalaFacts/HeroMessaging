using System.Collections.Concurrent;
using System.Data;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Configuration;
using HeroMessaging.Idempotency;
using HeroMessaging.Processing;
using HeroMessaging.Processing.Decorators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class EventBusTransactionIdempotencyTests
{
    [Fact]
    public async Task PublishAndWaitAsync_WithTransactions_RunsEachHandlerInOwnTransactionWithConfiguredIsolationLevel()
    {
        var counters = new Counters();
        var executor = new RecordingTransactionExecutor();
        await using var provider = BuildProvider(counters, executor, withIdempotency: false,
            configureTransactions: b => b.WithTransactions(IsolationLevel.RepeatableRead));
        var bus = provider.GetRequiredService<IEventBus>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };

        var receipt = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);

        Assert.True(receipt.Success);
        Assert.Equal(1, counters.First);
        Assert.Equal(1, counters.Second);
        Assert.Equal(2, executor.StartedCount);
        Assert.Equal(2, executor.CommittedCount);
        Assert.Equal(0, executor.RolledBackCount);
        Assert.All(executor.IsolationLevels, level => Assert.Equal(IsolationLevel.RepeatableRead, level));
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_CommitFailureDoesNotCacheSuccessAndRedeliveryRunsHandlerAgain()
    {
        var counters = new Counters();
        var executor = new RecordingTransactionExecutor(failingCommits: 1);
        await using var provider = BuildProvider(counters, executor, withIdempotency: true,
            configureTransactions: b => b.WithTransactions(), singleHandler: true);
        var bus = provider.GetRequiredService<IEventBus>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{@event.MessageId}:handler:{typeof(FirstHandler).FullName}";

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.False(first.Success);
        Assert.Equal(1, counters.First);
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        var second = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(second.Success);
        Assert.Equal(2, counters.First);
        Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        var third = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(third.Success);
        Assert.Equal(2, counters.First);
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_DuplicateEventHitsCacheWithoutOpeningTransaction()
    {
        var counters = new Counters();
        var executor = new RecordingTransactionExecutor();
        await using var provider = BuildProvider(counters, executor, withIdempotency: true,
            configureTransactions: b => b.WithTransactions(), singleHandler: true);
        var bus = provider.GetRequiredService<IEventBus>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        var second = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.Equal(1, counters.First);
        Assert.Equal(1, executor.StartedCount);
        Assert.Equal(1, executor.CommittedCount);
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_HandlerFailureRollsBackTransactionAndCachesIdempotentFailure()
    {
        var counters = new Counters { FirstThrows = () => new ArgumentException("invalid order payload") };
        var executor = new RecordingTransactionExecutor();
        await using var provider = BuildProvider(counters, executor, withIdempotency: true,
            configureTransactions: b => b.WithTransactions(), singleHandler: true);
        var bus = provider.GetRequiredService<IEventBus>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        var second = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);

        Assert.False(first.Success);
        Assert.False(second.Success);
        Assert.Equal(1, counters.First);
        Assert.Equal(1, executor.StartedCount);
        Assert.Equal(0, executor.CommittedCount);
        Assert.Equal(1, executor.RolledBackCount);
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_OneHandlerCommitFailureDoesNotAffectSiblingHandler()
    {
        var counters = new Counters();
        var executor = new RecordingTransactionExecutor
        {
            ShouldFailCommit = opName => opName.Contains(nameof(FirstHandler), StringComparison.Ordinal) && counters.First == 1
        };
        await using var provider = BuildProvider(counters, executor, withIdempotency: true,
            configureTransactions: b => b.WithTransactions());
        var bus = provider.GetRequiredService<IEventBus>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };
        var firstKey = $"idempotency:{@event.MessageId}:handler:{typeof(FirstHandler).FullName}";
        var secondKey = $"idempotency:{@event.MessageId}:handler:{typeof(SecondHandler).FullName}";

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.Equal(EventHandlerStatus.Failed,
            Assert.Single(first.Handlers, r => r.HandlerType == typeof(FirstHandler)).Status);
        Assert.Equal(EventHandlerStatus.Succeeded,
            Assert.Single(first.Handlers, r => r.HandlerType == typeof(SecondHandler)).Status);
        Assert.False(await store.ExistsAsync(firstKey, TestContext.Current.CancellationToken));
        Assert.True(await store.ExistsAsync(secondKey, TestContext.Current.CancellationToken));

        var second = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(second.Success);
        Assert.Equal(2, counters.First);
        Assert.Equal(1, counters.Second);
        Assert.True(await store.ExistsAsync(firstKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_InnerCommandIdempotencyDeferredUntilEventTransactionCommits()
    {
        var counters = new Counters();
        var commandCounter = new CommandCounter();
        var commandId = Guid.NewGuid();
        var commandKey = $"idempotency:{commandId}:handler:{typeof(InnerCommandHandler).FullName}";
        bool? commandKeyExistedBeforeCommit = null;

        var executor = new RecordingTransactionExecutor
        {
            ShouldFailCommit = opName => opName.Contains(nameof(CommandSendingEventHandler), StringComparison.Ordinal)
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(counters);
        services.AddSingleton(commandCounter);
        services.AddSingleton<ITransactionExecutor>(executor);
        services.AddSingleton<IUnitOfWorkFactory, FakeUnitOfWorkFactory>();
        services.AddSingleton<ICommandHandler<InnerCommand>, InnerCommandHandler>();
        services.AddSingleton<IEventHandler<OrderCreated>>(sp =>
            new CommandSendingEventHandler(sp.GetRequiredService<ICommandProcessor>(), commandId));

        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithEventBus()
            .WithOutbox()
            .WithInbox()
            .WithIdempotency()
            .WithTransactions();

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        executor.BeforeCommit = async opName =>
        {
            if (opName.Contains(nameof(CommandSendingEventHandler), StringComparison.Ordinal))
                commandKeyExistedBeforeCommit = await store.ExistsAsync(commandKey, TestContext.Current.CancellationToken);
        };

        var bus = provider.GetRequiredService<IEventBus>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.False(first.Success);
        Assert.Equal(1, commandCounter.Calls);
        Assert.Equal(2, executor.StartedCount);
        Assert.Equal(1, executor.CommittedCount);
        Assert.Equal(1, executor.RolledBackCount);
        Assert.False(commandKeyExistedBeforeCommit);
        Assert.False(await store.ExistsAsync(commandKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithNullEventIsolationLevel_DoesNotOpenTransactions()
    {
        var counters = new Counters();
        var executor = new RecordingTransactionExecutor();
        var config = new TransactionConfiguration { EventIsolationLevel = null };
        await using var provider = BuildProvider(counters, executor, withIdempotency: false,
            configureTransactions: b => b.WithTransactions(config));
        var bus = provider.GetRequiredService<IEventBus>();

        var receipt = await bus.PublishAndWaitAsync(new OrderCreated { MessageId = Guid.NewGuid() }, TestContext.Current.CancellationToken);

        Assert.True(receipt.Success);
        Assert.Equal(1, counters.First);
        Assert.Equal(1, counters.Second);
        Assert.Equal(0, executor.StartedCount);
    }

    [Fact]
    public async Task WithTransactions_WithOnlyUnitOfWorkFactoryRegistered_ResolvesDefaultTransactionExecutorAndCommits()
    {
        var counters = new Counters();
        var unitOfWorkFactory = new FakeUnitOfWorkFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(counters);
        services.AddSingleton<IUnitOfWorkFactory>(unitOfWorkFactory);
        services.AddSingleton<IEventHandler<OrderCreated>, FirstHandler>();

        var builder = services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithEventBus()
            .WithOutbox()
            .WithInbox();
        builder.Build();
        builder.WithTransactions();

        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IEventBus>();
        var receipt = await bus.PublishAndWaitAsync(new OrderCreated { MessageId = Guid.NewGuid() }, TestContext.Current.CancellationToken);

        Assert.True(receipt.Success);
        Assert.Equal(1, counters.First);
        Assert.Equal(1, unitOfWorkFactory.CreatedCount);
        Assert.Equal(1, unitOfWorkFactory.CommittedCount);
        Assert.Equal(0, unitOfWorkFactory.RolledBackCount);
    }

    [Fact]
    public async Task TransactionEventHandlerWrapper_CommitFailure_DropsDeferredIdempotencyRecord()
    {
        var commandCounter = new CommandCounter();
        var executor = new RecordingTransactionExecutor(failingCommits: 1);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(commandCounter);
        services.AddSingleton<ICommandHandler<InnerCommand>, InnerCommandHandler>();
        services.AddHeroMessaging().WithMediator().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var commandProcessor = provider.GetRequiredService<ICommandProcessor>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var commandId = Guid.NewGuid();
        var key = $"idempotency:{commandId}:handler:{typeof(InnerCommandHandler).FullName}";

        var wrapper = new TransactionEventHandlerWrapper<OrderCreated>(
            async (_, ct) => await commandProcessor.SendAsync(new InnerCommand { MessageId = commandId }, ct),
            executor);

        await Assert.ThrowsAsync<IOException>(
            () => wrapper.HandleAsync(new OrderCreated { MessageId = Guid.NewGuid() }, TestContext.Current.CancellationToken));

        Assert.Equal(1, commandCounter.Calls);
        Assert.Equal(1, executor.RolledBackCount);
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PublishAsync_FromTransactionalCommandHandler_DoesNotLeakEndedCommitScopeToEventBusOrSubsequentEvents()
    {
        var counters = new Counters();
        var commandCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var event1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var event1Id = Guid.NewGuid();
        var event2Id = Guid.NewGuid();
        var key1 = $"idempotency:{event1Id}:handler:{typeof(BarrierEventHandler).FullName}";
        var key2 = $"idempotency:{event2Id}:handler:{typeof(BarrierEventHandler).FullName}";

        var executor = new RecordingTransactionExecutor();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(counters);
        services.AddSingleton<ITransactionExecutor>(executor);
        services.AddSingleton<IUnitOfWorkFactory, FakeUnitOfWorkFactory>();
        services.AddSingleton<IEventHandler<OrderCreated>>(
            _ => new BarrierEventHandler(counters, event1Id, commandCommitted.Task, event1Done));
        services.AddSingleton<ICommandHandler<InnerCommand>>(sp =>
            new PublishingCommandHandler(sp.GetRequiredService<IEventBus>(), event1Id));

        var builder = services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithEventBus(options => options.MaxDegreeOfParallelism = 1)
            .WithOutbox()
            .WithInbox()
            .WithIdempotency();
        builder.WithTransactions();

        await using var provider = services.BuildServiceProvider();
        var commandProcessor = provider.GetRequiredService<ICommandProcessor>();
        var bus = provider.GetRequiredService<IEventBus>();
        var store = provider.GetRequiredService<IIdempotencyStore>();

        await commandProcessor.SendAsync(new InnerCommand { MessageId = Guid.NewGuid() }, TestContext.Current.CancellationToken);
        commandCommitted.TrySetResult();
        await event1Done.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var r1 = await bus.PublishAndWaitAsync(new OrderCreated { MessageId = event1Id }, TestContext.Current.CancellationToken);
        Assert.True(r1.Success);

        var r2First = await bus.PublishAndWaitAsync(new OrderCreated { MessageId = event2Id }, TestContext.Current.CancellationToken);
        var r2Second = await bus.PublishAndWaitAsync(new OrderCreated { MessageId = event2Id }, TestContext.Current.CancellationToken);
        Assert.True(r2First.Success);
        Assert.True(r2Second.Success);

        Assert.True(await store.ExistsAsync(key1, TestContext.Current.CancellationToken));
        Assert.True(await store.ExistsAsync(key2, TestContext.Current.CancellationToken));
        Assert.Equal(2, counters.First);
    }

    [Fact]
    public async Task PublishAndWaitAsync_WithTransactionsAndIdempotency_InvalidOperationExceptionOnCommitDoesNotPoisonIdempotencyCache()
    {
        var counters = new Counters();
        var attempts = 0;
        var executor = new RecordingTransactionExecutor
        {
            CommitExceptionFactory = opName =>
                opName.Contains(nameof(FirstHandler), StringComparison.Ordinal) && Interlocked.Increment(ref attempts) == 1
                    ? new InvalidOperationException("This NpgsqlTransaction has completed; it is no longer usable.")
                    : null
        };
        await using var provider = BuildProvider(counters, executor, withIdempotency: true,
            configureTransactions: b => b.WithTransactions(), singleHandler: true);
        var bus = provider.GetRequiredService<IEventBus>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{@event.MessageId}:handler:{typeof(FirstHandler).FullName}";

        var first = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.False(first.Success);
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        var second = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(second.Success);
        Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        var third = await bus.PublishAndWaitAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(third.Success);
        Assert.Equal(2, counters.First);
    }

    [Fact]
    public async Task MessageProcessingPipelineBuilder_UseIdempotency_DefersSuccessRecordUntilSurroundingTransactionCommits()
    {
        var counters = new Counters();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(counters);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var handler = new FirstHandler(counters);
        var @event = new OrderCreated { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{@event.MessageId}:handler:{typeof(FirstHandler).FullName}";
        bool? keyExistedBeforeCommit = null;

        var pipeline = new MessageProcessingPipelineBuilder(provider)
            .UseIdempotency()
            .Build(new CoreMessageProcessor((msg, ctx, ct) =>
                new ValueTask(handler.HandleAsync((OrderCreated)msg, ct))));

        var executor = new RecordingTransactionExecutor(failingCommits: 1)
        {
            BeforeCommit = async _ =>
            {
                keyExistedBeforeCommit ??= await store.ExistsAsync(key, TestContext.Current.CancellationToken);
            }
        };

        var wrapper = new TransactionEventHandlerWrapper<OrderCreated>(
            async (evt, ct) =>
            {
                var ctx = new ProcessingContext("PipelineTest") { Handler = handler, HandlerType = typeof(FirstHandler) };
                var res = await pipeline.ProcessAsync(evt, ctx, ct).ConfigureAwait(false);
                if (!res.Success)
                    throw res.Exception ?? new InvalidOperationException(res.Message);
            },
            executor);

        await Assert.ThrowsAsync<IOException>(() => wrapper.HandleAsync(@event, TestContext.Current.CancellationToken));
        Assert.False(keyExistedBeforeCommit);
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        await wrapper.HandleAsync(@event, TestContext.Current.CancellationToken);
        Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        await wrapper.HandleAsync(@event, TestContext.Current.CancellationToken);
        Assert.Equal(2, counters.First);
    }

    [Fact]
    public async Task IdempotencyCommitScope_ConcurrentTryDeferAndEndComplete_WritesEachRecordExactlyOnce()
    {
        for (var i = 0; i < 1000; i++)
        {
            try
            {
                var scope = IdempotencyCommitScope.Begin();
                Assert.NotNull(scope);
                var writes = 0;
                using var start = new ManualResetEventSlim(false);

                var deferTask = Task.Run(() =>
                {
                    start.Wait();
                    if (!scope.TryDefer(_ =>
                        {
                            Interlocked.Increment(ref writes);
                            return default;
                        }))
                    {
                        Interlocked.Increment(ref writes);
                    }
                }, TestContext.Current.CancellationToken);

                var completeTask = Task.Run(async () =>
                {
                    start.Wait();
                    IdempotencyCommitScope.End(scope);
                    await scope.CompleteAsync().ConfigureAwait(false);
                }, TestContext.Current.CancellationToken);

                start.Set();
                await Task.WhenAll(deferTask, completeTask);
                Assert.Equal(1, Volatile.Read(ref writes));
            }
            finally
            {
                IdempotencyCommitScope.ClearAmbient();
            }
        }
    }

    private static ServiceProvider BuildProvider(
        Counters counters,
        ITransactionExecutor executor,
        bool withIdempotency,
        Action<IHeroMessagingBuilder> configureTransactions,
        bool singleHandler = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(counters);
        services.AddSingleton(executor);
        services.AddSingleton<IUnitOfWorkFactory, FakeUnitOfWorkFactory>();
        services.AddSingleton<IEventHandler<OrderCreated>, FirstHandler>();
        if (!singleHandler)
            services.AddSingleton<IEventHandler<OrderCreated>, SecondHandler>();

        var builder = services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithEventBus()
            .WithOutbox()
            .WithInbox();
        if (withIdempotency)
            builder.WithIdempotency();
        else
            builder.Build();
        configureTransactions(builder);

        return services.BuildServiceProvider();
    }

    public sealed record OrderCreated : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    public sealed record InnerCommand : ICommand
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    public sealed class Counters
    {
        private int _first;
        private int _second;
        public Func<Exception?>? FirstThrows { get; init; }
        public int First => Volatile.Read(ref _first);
        public int Second => Volatile.Read(ref _second);
        public void HitFirst() => Interlocked.Increment(ref _first);
        public void HitSecond() => Interlocked.Increment(ref _second);
    }

    public sealed class CommandCounter
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public void Hit() => Interlocked.Increment(ref _calls);
    }

    public sealed class FirstHandler(Counters counters) : IEventHandler<OrderCreated>
    {
        public Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default)
        {
            counters.HitFirst();
            var failure = counters.FirstThrows?.Invoke();
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    public sealed class SecondHandler(Counters counters) : IEventHandler<OrderCreated>
    {
        public Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default)
        {
            counters.HitSecond();
            return Task.CompletedTask;
        }
    }

    public sealed class InnerCommandHandler(CommandCounter counter) : ICommandHandler<InnerCommand>
    {
        public Task HandleAsync(InnerCommand command, CancellationToken cancellationToken = default)
        {
            counter.Hit();
            return Task.CompletedTask;
        }
    }

    public sealed class CommandSendingEventHandler(ICommandProcessor commandProcessor, Guid commandId) : IEventHandler<OrderCreated>
    {
        public Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default)
            => commandProcessor.SendAsync(new InnerCommand { MessageId = commandId }, cancellationToken);
    }

    public sealed class PublishingCommandHandler(IEventBus eventBus, Guid eventId) : ICommandHandler<InnerCommand>
    {
        public Task HandleAsync(InnerCommand command, CancellationToken cancellationToken = default)
            => eventBus.PublishAsync(new OrderCreated { MessageId = eventId }, cancellationToken);
    }

    public sealed class BarrierEventHandler(
        Counters counters,
        Guid barrierEventId,
        Task waitForCommandCommit,
        TaskCompletionSource barrierEventDone) : IEventHandler<OrderCreated>
    {
        public async Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default)
        {
            if (@event.MessageId == barrierEventId)
            {
                await waitForCommandCommit.ConfigureAwait(false);
                counters.HitFirst();
                barrierEventDone.TrySetResult();
                return;
            }

            counters.HitFirst();
        }
    }

    private sealed class RecordingTransactionExecutor(int failingCommits = 0) : ITransactionExecutor
    {
        private int _remainingFailures = failingCommits;
        private int _started;
        private int _committed;
        private int _rolledBack;
        private readonly ConcurrentQueue<IsolationLevel> _levels = new();

        public int StartedCount => Volatile.Read(ref _started);
        public int CommittedCount => Volatile.Read(ref _committed);
        public int RolledBackCount => Volatile.Read(ref _rolledBack);
        public Func<string, Task>? BeforeCommit { get; set; }
        public Func<string, bool>? ShouldFailCommit { get; init; }
        public Func<string, Exception?>? CommitExceptionFactory { get; init; }

        public IReadOnlyList<IsolationLevel> IsolationLevels => [.. _levels];

        public async Task ExecuteInTransactionAsync(
            Func<CancellationToken, Task> operation,
            string operationName,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default)
        {
            await ExecuteInTransactionAsync<object?>(async ct =>
            {
                await operation(ct).ConfigureAwait(false);
                return null;
            }, operationName, isolationLevel, cancellationToken).ConfigureAwait(false);
        }

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<TResult>> operation,
            string operationName,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _started);
            _levels.Enqueue(isolationLevel);

            try
            {
                var result = await operation(cancellationToken).ConfigureAwait(false);
                if (BeforeCommit is not null)
                    await BeforeCommit(operationName).ConfigureAwait(false);

                if (CommitExceptionFactory?.Invoke(operationName) is { } commitException)
                    throw commitException;

                if ((ShouldFailCommit?.Invoke(operationName) ?? false) || Interlocked.Decrement(ref _remainingFailures) >= 0)
                    throw new IOException($"commit failed for {operationName}");

                Interlocked.Increment(ref _committed);
                return result;
            }
            catch
            {
                Interlocked.Increment(ref _rolledBack);
                throw;
            }
        }
    }

    private sealed class FakeUnitOfWorkFactory : IUnitOfWorkFactory
    {
        private int _created;
        private int _committed;
        private int _rolledBack;

        public int CreatedCount => Volatile.Read(ref _created);
        public int CommittedCount => Volatile.Read(ref _committed);
        public int RolledBackCount => Volatile.Read(ref _rolledBack);

        private void RecordCommitted() => Interlocked.Increment(ref _committed);
        private void RecordRolledBack() => Interlocked.Increment(ref _rolledBack);

        public Task<IUnitOfWork> CreateAsync(CancellationToken cancellationToken = default)
            => CreateAsync(IsolationLevel.ReadCommitted, cancellationToken);

        public Task<IUnitOfWork> CreateAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _created);
            return Task.FromResult<IUnitOfWork>(new FakeUnitOfWork(this, isolationLevel));
        }

        private sealed class FakeUnitOfWork(FakeUnitOfWorkFactory owner, IsolationLevel isolationLevel) : IUnitOfWork
        {
            public bool IsTransactionActive { get; private set; } = true;
            public IsolationLevel IsolationLevel { get; } = isolationLevel;
            public IOutboxStorage OutboxStorage => throw new NotSupportedException();
            public IInboxStorage InboxStorage => throw new NotSupportedException();
            public IQueueStorage QueueStorage => throw new NotSupportedException();
            public IMessageStorage MessageStorage => throw new NotSupportedException();

            public Task BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default)
            {
                IsTransactionActive = true;
                return Task.CompletedTask;
            }

            public Task CommitAsync(CancellationToken cancellationToken = default)
            {
                IsTransactionActive = false;
                owner.RecordCommitted();
                return Task.CompletedTask;
            }

            public Task RollbackAsync(CancellationToken cancellationToken = default)
            {
                IsTransactionActive = false;
                owner.RecordRolledBack();
                return Task.CompletedTask;
            }

            public Task SavepointAsync(string savepointName, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackToSavepointAsync(string savepointName, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
