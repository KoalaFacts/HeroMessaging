using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class EventBusNativeAotDispatchTests
{
    private sealed record OrderEvent(string OrderId) : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed record UnhandledEvent : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class FirstOrderHandler(Action<OrderEvent> onHandle) : IEventHandler<OrderEvent>
    {
        public Task HandleAsync(OrderEvent @event, CancellationToken cancellationToken = default)
        {
            onHandle(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class SecondOrderHandler(Action<OrderEvent> onHandle) : IEventHandler<OrderEvent>
    {
        public Task HandleAsync(OrderEvent @event, CancellationToken cancellationToken = default)
        {
            onHandle(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class ScopedOrderHandler(Counter counter) : IEventHandler<OrderEvent>, IDisposable
    {
        public Task HandleAsync(OrderEvent @event, CancellationToken cancellationToken = default)
        {
            counter.IncrementCalls();
            return Task.CompletedTask;
        }

        public void Dispose() => counter.IncrementDisposals();
    }

    private sealed class Counter
    {
        private int _calls;
        private int _disposals;
        public int Calls => Volatile.Read(ref _calls);
        public int Disposals => Volatile.Read(ref _disposals);
        public void IncrementCalls() => Interlocked.Increment(ref _calls);
        public void IncrementDisposals() => Interlocked.Increment(ref _disposals);
    }

    private sealed class PlainProvider(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) => inner.GetService(serviceType);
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

    private static IServiceCollection AddGeneratedOrderEventDispatcher(IServiceCollection services)
    {
        services.AddKeyedSingleton(
            (typeof(IEventHandler<>), typeof(OrderEvent)),
            Tuple.Create<Func<IServiceProvider, IEnumerable<object>>, Type, Func<object, object, CancellationToken, Task>>(
                static provider => provider.GetServices<IEventHandler<OrderEvent>>(),
                typeof(IEventHandler<OrderEvent>),
                static (h, message, token) => ((IEventHandler<OrderEvent>)h).HandleAsync((OrderEvent)message, token)));
        return services;
    }

    [Fact]
    public async Task GeneratedDispatch_SingleAndMultipleHandlers_DispatchesViaPublishAndReceipt()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstCalls = 0;
        var secondCalls = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = AddGeneratedOrderEventDispatcher(new ServiceCollection())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<OrderEvent>>(new FirstOrderHandler(_ =>
            {
                if (Interlocked.Increment(ref firstCalls) + Volatile.Read(ref secondCalls) == 2)
                    done.TrySetResult();
            }))
            .AddSingleton<IEventHandler<OrderEvent>>(new SecondOrderHandler(_ =>
            {
                if (Interlocked.Increment(ref secondCalls) + Volatile.Read(ref firstCalls) == 2)
                    done.TrySetResult();
            }));

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var bus = new EventBus(provider, useGeneratedDispatch: true, logger: NullLogger<EventBus>.Instance);

        await bus.PublishAsync(new OrderEvent("ord-1"), ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var receipt = await bus.PublishAndWaitAsync(new OrderEvent("ord-2"), ct);
        Assert.True(receipt.Success);
        Assert.Equal(2, receipt.Handlers.Count);
        Assert.Equal(2, firstCalls);
        Assert.Equal(2, secondCalls);
        Assert.Equal(2, bus.GetMetrics().PublishedCount);
        Assert.Equal(2, bus.GetMetrics().RegisteredHandlers);
    }

    [Fact]
    public async Task GeneratedDispatch_UnhandledEvent_ReturnsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection().AddSingleton(TimeProvider.System);
        await using var provider = services.BuildServiceProvider();
        await using var bus = new EventBus(provider, useGeneratedDispatch: true, logger: NullLogger<EventBus>.Instance);

        await bus.PublishAsync(new UnhandledEvent(), ct);
        var receipt = await bus.PublishAndWaitAsync(new UnhandledEvent(), ct);

        Assert.True(receipt.Success);
        Assert.Empty(receipt.Handlers);
        Assert.Equal(0, bus.GetMetrics().PublishedCount);
    }

    [Fact]
    public async Task GeneratedDispatch_RespectsScopedLifetimeAndSingleDisposal()
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new Counter();
        var services = AddGeneratedOrderEventDispatcher(new ServiceCollection())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(counter)
            .AddScoped<IEventHandler<OrderEvent>, ScopedOrderHandler>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using (var scope = provider.CreateAsyncScope())
        {
            await using var bus = new EventBus(scope.ServiceProvider, useGeneratedDispatch: true, logger: NullLogger<EventBus>.Instance);
            var r1 = await bus.PublishAndWaitAsync(new OrderEvent("s1"), ct);
            var r2 = await bus.PublishAndWaitAsync(new OrderEvent("s2"), ct);
            Assert.True(r1.Success && r2.Success);
            Assert.Equal(2, counter.Calls);
            Assert.Equal(0, counter.Disposals);
        }

        Assert.Equal(1, counter.Disposals);
    }

    [Fact]
    public async Task GeneratedDispatch_WithIdempotency_DeduplicatesPerConcreteHandler()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstCalls = 0;
        var secondCalls = 0;
        var store = new RecordingIdempotencyStore(new InMemoryIdempotencyStore(TimeProvider.System));
        var services = AddGeneratedOrderEventDispatcher(new ServiceCollection())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<OrderEvent>>(new FirstOrderHandler(_ => Interlocked.Increment(ref firstCalls)))
            .AddSingleton<IEventHandler<OrderEvent>>(new SecondOrderHandler(_ => Interlocked.Increment(ref secondCalls)))
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var bus = new EventBus(provider, useGeneratedDispatch: true, logger: NullLogger<EventBus>.Instance);

        var evt = new OrderEvent("idem-1");
        var first = await bus.PublishAndWaitAsync(evt, ct);
        var second = await bus.PublishAndWaitAsync(evt, ct);

        Assert.True(first.Success && second.Success);
        Assert.Equal(1, firstCalls);
        Assert.Equal(1, secondCalls);
        Assert.Contains(store.StoredKeys, key => key == $"idempotency:{evt.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(FirstOrderHandler))}");
        Assert.Contains(store.StoredKeys, key => key == $"idempotency:{evt.MessageId}:handler:{HandlerScopedIdempotencyPolicy.HandlerName(typeof(SecondOrderHandler))}");
    }

    [Fact]
    public async Task GeneratedDispatch_NonKeyedProvider_FailsExplicitly()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = AddGeneratedOrderEventDispatcher(new ServiceCollection())
            .AddSingleton(TimeProvider.System);
        await using var provider = services.BuildServiceProvider();
        await using var bus = new EventBus(new PlainProvider(provider), useGeneratedDispatch: true, logger: NullLogger<EventBus>.Instance);

        var err = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new OrderEvent("err"), ct));
        Assert.Contains("AddGeneratedHandlers", err.Message, StringComparison.Ordinal);

        var receiptErr = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAndWaitAsync(new OrderEvent("err"), ct));
        Assert.Contains("AddGeneratedHandlers", receiptErr.Message, StringComparison.Ordinal);
    }
}
