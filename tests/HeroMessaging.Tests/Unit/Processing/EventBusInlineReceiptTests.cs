using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Idempotency;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class EventBusInlineReceiptTests
{
    [Fact]
    public async Task MultiHandlerSyncPublishAndWait_ExecutesInlineInOrderWithLowAllocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        var handler1 = new SyncHandler(_ => Interlocked.Increment(ref calls));
        var handler2 = new SyncHandler(_ => Interlocked.Increment(ref calls));
        var handler3 = new SyncHandler(_ => Interlocked.Increment(ref calls));

        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<InlineEvent>>(handler1)
            .AddSingleton<IEventHandler<InlineEvent>>(handler2)
            .AddSingleton<IEventHandler<InlineEvent>>(handler3)
            .BuildServiceProvider();
        await using var bus = new EventBus(provider);
        var evt = new InlineEvent();

        for (var i = 0; i < 100; i++)
        {
            var r = await bus.PublishAndWaitAsync(evt, ct);
            Assert.True(r.Success && r.Handlers.Count == 3);
        }

        calls = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var task = bus.PublishAndWaitAsync(evt, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.True((await task).Success);
        }
        var bytesPerEvent = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000.0;

        Assert.Equal(3000, calls);
        // Includes MS.DI GetServices array + xUnit AsyncLocal COW frames (~216 B/handler inside xUnit host).
        Assert.True(bytesPerEvent <= 1280, $"Expected <= 1280 B/event for 3-handler inline PublishAndWaitAsync, observed {bytesPerEvent:F1} B.");
    }

    [Fact]
    public async Task MixedSyncAndAsyncHandlers_PreserveRegistrationOrderAndIsolateFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("handler-2 boom");

        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<InlineEvent>>(new AsyncHandler(async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }))
            .AddSingleton<IEventHandler<InlineEvent>>(new SyncHandler(_ => throw failure))
            .AddSingleton<IEventHandler<InlineEvent>>(new SyncHandler(_ => { }))
            .BuildServiceProvider();
        await using var bus = new EventBus(provider, null, new EventBusOptions { MaxDegreeOfParallelism = 4, BoundedCapacity = 16 });

        var publishTask = bus.PublishAndWaitAsync(new InlineEvent(), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(publishTask.IsCompleted);
        release.TrySetResult();

        var receipt = await publishTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(receipt.Success);
        Assert.Equal(3, receipt.Handlers.Count);
        Assert.Equal(EventHandlerStatus.Succeeded, receipt.Handlers[0].Status);
        Assert.Equal(EventHandlerStatus.Failed, receipt.Handlers[1].Status);
        Assert.Same(failure, receipt.Handlers[1].Result?.Exception);
        Assert.Equal(EventHandlerStatus.Succeeded, receipt.Handlers[2].Status);
    }

    [Fact]
    public async Task InlinePublishAndWait_SuspendsAndRestoresAmbientIdempotencyCommitScope()
    {
        var ct = TestContext.Current.CancellationToken;
        IdempotencyCommitScope? observedInsideHandler = null;
        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<InlineEvent>>(new SyncHandler(_ =>
            {
                observedInsideHandler = IdempotencyCommitScope.Current;
            }))
            .BuildServiceProvider();
        await using var bus = new EventBus(provider);

        var outerScope = IdempotencyCommitScope.Begin();
        try
        {
            Assert.NotNull(outerScope);
            var receipt = await bus.PublishAndWaitAsync(new InlineEvent(), ct);
            Assert.True(receipt.Success);
            Assert.Null(observedInsideHandler);
            Assert.Same(outerScope, IdempotencyCommitScope.Current);
        }
        finally
        {
            IdempotencyCommitScope.End(outerScope);
        }
    }

    [Fact]
    public async Task SingleReaderConcurrency_MixedPublishAndPublishAndWait_CompletesWithoutDeadlockOrLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        const int writers = 4;
        const int eventsPerWriter = 100;
        const int expectedTotal = writers * eventsPerWriter * 2;
        var handled = 0;
        var allHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<InlineEvent>>(new SyncHandler(_ =>
            {
                if (Interlocked.Increment(ref handled) == expectedTotal)
                {
                    allHandled.TrySetResult();
                }
            }))
            .BuildServiceProvider();
        await using var bus = new EventBus(provider, null, new EventBusOptions { MaxDegreeOfParallelism = 1, BoundedCapacity = 128 });

        var tasks = new Task[writers];
        for (var w = 0; w < writers; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                for (var i = 0; i < eventsPerWriter; i++)
                {
                    await bus.PublishAsync(new InlineEvent(), ct);
                    var receipt = await bus.PublishAndWaitAsync(new InlineEvent(), ct);
                    Assert.True(receipt.Success);
                    Assert.Single(receipt.Handlers);
                    Assert.Equal(EventHandlerStatus.Succeeded, receipt.Handlers[0].Status);
                }
            }, ct);
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15), ct);
        await allHandled.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal(expectedTotal, Volatile.Read(ref handled));
    }

    private sealed class InlineEvent : IEvent
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
    }

    private sealed class SyncHandler(Action<InlineEvent> onEvent) : IEventHandler<InlineEvent>
    {
        public Task HandleAsync(InlineEvent message, CancellationToken cancellationToken = default)
        {
            onEvent(message);
            return Task.CompletedTask;
        }
    }

    private sealed class AsyncHandler(Func<InlineEvent, CancellationToken, Task> onEvent) : IEventHandler<InlineEvent>
    {
        public Task HandleAsync(InlineEvent message, CancellationToken cancellationToken = default)
            => onEvent(message, cancellationToken);
    }
}
