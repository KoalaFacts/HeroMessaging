using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HeroMessaging.AotSmoke;

internal static class EventBusScenarios
{
    public static async Task RunAsync()
    {
        // 1. Single & multi-handler PublishAsync + PublishAndWaitAsync on real NativeAOT
        var state = new ProbeState();
        var secondState = new ProbeState();
        await using (var provider = BaseServices(state)
            .AddSingleton<IEventHandler<ProbeEvent>>(new SecondProbeHandler(secondState))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using var bus = EventBus.CreateAot(provider, logger: null, options: null);
            var message = new ProbeEvent { Value = 7 };
            var receipt = await bus.PublishAndWaitAsync(message).WaitAsync(TimeSpan.FromSeconds(5));
            Require(receipt.Success && receipt.Handlers.Count == 2, "multi-handler receipt succeeded");
            Require(state.Calls == 1 && secondState.Calls == 1, "both handlers executed once");
            Require(bus.GetMetrics().PublishedCount == 1 && bus.GetMetrics().RegisteredHandlers == 2, "eventbus metrics");
        }

        // 2. Unhandled event returns cleanly
        await using (var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider())
        {
            await using var bus = EventBus.CreateAot(provider, logger: null, options: null);
            await bus.PublishAsync(new UnhandledProbeEvent()).WaitAsync(TimeSpan.FromSeconds(5));
            var receipt = await bus.PublishAndWaitAsync(new UnhandledProbeEvent()).WaitAsync(TimeSpan.FromSeconds(5));
            Require(receipt.Success && receipt.Handlers.Count == 0, "unhandled event receipt empty");
        }

        // 3. Handler failure isolation & metrics
        var healthyState = new ProbeState();
        await using (var provider = BaseServices(new ProbeState())
            .RemoveAll<IEventHandler<ProbeEvent>>()
            .AddSingleton<IEventHandler<ProbeEvent>>(new FailingProbeHandler())
            .AddSingleton<IEventHandler<ProbeEvent>>(new SecondProbeHandler(healthyState))
            .BuildServiceProvider())
        {
            await using var bus = EventBus.CreateAot(provider, logger: null, options: null);
            var receipt = await bus.PublishAndWaitAsync(new ProbeEvent { Value = 13 }).WaitAsync(TimeSpan.FromSeconds(5));
            Require(!receipt.Success && receipt.Handlers.Count == 2, "partial failure receipt");
            Require(healthyState.Calls == 1 && bus.GetMetrics().FailedCount == 1, "failure isolated and counted");
        }

        // 4. Scoped handler lifetime and single disposal
        var scopeState = new ProbeState();
        var scopedServices = BaseServices(scopeState);
        scopedServices.RemoveAll<IEventHandler<ProbeEvent>>();
        scopedServices.AddScoped<IEventHandler<ProbeEvent>, ProbeHandler>();
        await using (var provider = scopedServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using (var scope = provider.CreateAsyncScope())
            {
                await using var bus = EventBus.CreateAot(scope.ServiceProvider, logger: null, options: null);
                var r1 = await bus.PublishAndWaitAsync(new ProbeEvent { Value = 1 }).WaitAsync(TimeSpan.FromSeconds(5));
                var r2 = await bus.PublishAndWaitAsync(new ProbeEvent { Value = 2 }).WaitAsync(TimeSpan.FromSeconds(5));
                Require(r1.Success && r2.Success && scopeState.Calls == 2 && scopeState.Disposals == 0, "scoped event handler reused");
            }
            Require(scopeState.Disposals == 1, "scoped event handler disposed once");
        }

        // 5. Idempotency deduplication per concrete handler
        var idemState = new ProbeState();
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        await using (var provider = BaseServices(idemState)
            .AddSingleton<IIdempotencyStore>(store)
            .AddSingleton<IIdempotencyPolicy>(new DefaultIdempotencyPolicy())
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            await using var bus = EventBus.CreateAot(provider, logger: null, options: null);
            var evt = new ProbeEvent { Value = 99 };
            var first = await bus.PublishAndWaitAsync(evt).WaitAsync(TimeSpan.FromSeconds(5));
            var second = await bus.PublishAndWaitAsync(evt).WaitAsync(TimeSpan.FromSeconds(5));
            Require(first.Success && second.Success && idemState.Calls == 1, "idempotent event handler runs once");
        }

        // 6. Custom non-keyed provider fails explicitly on NativeAOT
        await using (var provider = BaseServices(new ProbeState()).BuildServiceProvider())
        {
            await using var bus = EventBus.CreateAot(new PlainProvider(provider), logger: null, options: null);
            Exception? captured = null;
            try
            {
                await bus.PublishAsync(new ProbeEvent { Value = 0 });
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            Require(captured is InvalidOperationException error && error.Message.Contains("AddGeneratedHandlers", StringComparison.Ordinal),
                "non-keyed provider rejected explicitly on NativeAOT EventBus");
        }

        Console.WriteLine("EVENTBUS_SCENARIOS_PASS scenarios=6 multi-handler/unhandled/isolation/scope/idempotency/provider");
    }

    private static IServiceCollection BaseServices(ProbeState state) =>
        new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(state)
            .AddSingleton<HeroMessaging.Abstractions.Storage.IBasicMessageStorage>(new HeroMessaging.Storage.InMemoryMessageStorage(TimeProvider.System))
            .AddSingleton(new QueryScenarios.QueryState())
            .AddSingleton<Func<QueryScenarios.ProbeQuery, CancellationToken, Task<string>>>(static (_, _) => throw new InvalidOperationException("Query scenario is not configured."))
            .AddSingleton(new CommandScenarios.CommandState())
            .AddSingleton<Func<CommandScenarios.ProbeCommand, CancellationToken, Task>>(static (_, _) => throw new InvalidOperationException("Command scenario is not configured."))
            .AddSingleton<Func<CommandScenarios.ProbeResponseCommand, CancellationToken, Task<string>>>(static (_, _) => throw new InvalidOperationException("Command response scenario is not configured."))
            .AddGeneratedHandlers();

    private static void Require(bool condition, string behavior)
    {
        if (!condition) throw new InvalidOperationException("EventBus behavior failed: " + behavior);
    }

    private sealed class SecondProbeHandler(ProbeState state) : IEventHandler<ProbeEvent>
    {
        public Task HandleAsync(ProbeEvent message, CancellationToken cancellationToken = default)
        {
            state.Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingProbeHandler : IEventHandler<ProbeEvent>
    {
        public Task HandleAsync(ProbeEvent message, CancellationToken cancellationToken = default)
            => Task.FromException(new InvalidOperationException("boom"));
    }

    private sealed record UnhandledProbeEvent : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class PlainProvider(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) => inner.GetService(serviceType);
    }
}
