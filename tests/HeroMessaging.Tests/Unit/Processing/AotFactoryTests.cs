#if NET8_0_OR_GREATER
using System.Text.Json.Serialization;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Processing;
using HeroMessaging.Storage;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class AotFactoryTests
{
    public sealed record SampleCommand(string Value) : ICommand
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    public sealed record SampleQuery(string Value) : IQuery<string>
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    public sealed record SampleEvent(string Value) : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    [Fact]
    public async Task CreateAotProcessors_DispatchThroughKeyedGeneratedDelegates()
    {
        var ct = TestContext.Current.CancellationToken;
        var commandHandled = false;
        var eventHandled = false;

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedTransient(
            (typeof(ICommandHandler<>), typeof(SampleCommand)),
            (_, _) => Tuple.Create<object, Type, Func<object, object, CancellationToken, Task>>(
                new object(),
                typeof(ICommandHandler<SampleCommand>),
                (_, _, _) => { commandHandled = true; return Task.CompletedTask; }));
        services.AddKeyedTransient(
            (typeof(IQueryHandler<,>), typeof(SampleQuery)),
            (_, _) => (Func<object, CancellationToken, Task<string>>)((q, _) => Task.FromResult(((SampleQuery)q).Value + "!")));
        services.AddKeyedTransient(
            (typeof(IEventHandler<>), typeof(SampleEvent)),
            (_, _) => Tuple.Create<Func<IServiceProvider, IEnumerable<object>>, Type, Func<object, object, CancellationToken, Task>>(
                _ => [new object()],
                typeof(IEventHandler<SampleEvent>),
                (_, _, _) => { eventHandled = true; return Task.CompletedTask; }));

        await using var provider = services.BuildServiceProvider();
        await using var cmd = CommandProcessor.CreateAot(provider);
        await using var qry = QueryProcessor.CreateAot(provider);
        await using var bus = EventBus.CreateAot(provider);
        await using var outbox = OutboxProcessor.CreateAot(new InMemoryOutboxStorage(TimeProvider.System), provider, NullLogger<OutboxProcessor>.Instance, TimeProvider.System);

        await cmd.SendAsync(new SampleCommand("hi"), ct);
        var answer = await qry.SendAsync(new SampleQuery("ok"), ct);
        var receipt = await bus.PublishAndWaitAsync(new SampleEvent("evt"), ct);

        Assert.True(commandHandled);
        Assert.Equal("ok!", answer);
        Assert.True(receipt.Success);
        Assert.True(eventHandled);
        Assert.NotNull(outbox);
    }

    [Fact]
    public void DefaultMessageTypeResolver_WithExplicitNullFallback_ReturnsNullWithoutTypeGetType()
    {
        var primary = new RegisteredMessageTypeResolver().Register<SampleEvent>();
        var resolver = new DefaultMessageTypeResolver(primary, fallbackResolver: null);

        Assert.Equal(typeof(SampleEvent), resolver.Resolve(nameof(SampleEvent)));
        Assert.Null(resolver.Resolve(typeof(SampleCommand).AssemblyQualifiedName!));
    }

    [Fact]
    public async Task AddHeroMessagingAot_RegistersCoreServicesWithoutReflectionFallbacks()
    {
        var services = new ServiceCollection();
        services.AddHeroMessagingAot(AotFactoryJsonContext.Default, b => b
            .WithMediator()
            .WithEventBus()
            .WithOutbox()
            .UseInMemoryStorage());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.NotNull(provider.GetRequiredService<IHeroMessaging>());
        Assert.NotNull(provider.GetRequiredService<ICommandProcessor>());
        Assert.NotNull(provider.GetRequiredService<IQueryProcessor>());
        Assert.NotNull(provider.GetRequiredService<IEventBus>());
        Assert.NotNull(provider.GetRequiredService<IOutboxProcessor>());
        Assert.NotNull(provider.GetRequiredService<IJsonSerializer>());
    }
}

[JsonSerializable(typeof(AotFactoryTests.SampleEvent))]
internal sealed partial class AotFactoryJsonContext : JsonSerializerContext
{
}
#endif
