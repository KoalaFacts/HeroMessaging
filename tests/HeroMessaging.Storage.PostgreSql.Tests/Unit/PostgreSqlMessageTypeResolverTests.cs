using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Storage.PostgreSql.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class PostgreSqlMessageTypeResolverTests
{
    private const string ConnectionString = "Host=127.0.0.1;Port=1;Database=RegistrationOnly;Username=test;Password=test";

    [Fact]
    public void UsePostgreSql_WithOptionsResolver_ConstructsStorageProviders()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<TestMessage>("pg.test.v1");
        var options = new PostgreSqlStorageOptions
        {
            ConnectionString = ConnectionString,
            AutoCreateTables = false,
            MessageTypeResolver = resolver
        };

        var builder = new ServiceCollection().AddHeroMessaging();
        builder.UsePostgreSql(options);

        using var provider = builder.Build().BuildServiceProvider();
        Assert.Same(resolver, provider.GetRequiredService<PostgreSqlStorageOptions>().MessageTypeResolver);
        Assert.IsType<PostgreSqlMessageStorage>(provider.GetRequiredService<IMessageStorage>());
        Assert.IsType<PostgreSqlOutboxStorage>(provider.GetRequiredService<IOutboxStorage>());
        Assert.IsType<PostgreSqlInboxStorage>(provider.GetRequiredService<IInboxStorage>());
    }

    [Fact]
    public void UsePostgreSql_WithDiRegisteredResolver_ConstructsStorageProviders()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<TestMessage>("pg.di.v1");
        var services = new ServiceCollection();
        services.AddSingleton<IMessageTypeResolver>(resolver);
        var builder = services.AddHeroMessaging();
        builder.UsePostgreSql(new PostgreSqlStorageOptions
        {
            ConnectionString = ConnectionString,
            AutoCreateTables = false
        });

        using var provider = builder.Build().BuildServiceProvider();
        Assert.Same(resolver, provider.GetRequiredService<IMessageTypeResolver>());
        Assert.IsType<PostgreSqlMessageStorage>(provider.GetRequiredService<IMessageStorage>());
        Assert.IsType<PostgreSqlOutboxStorage>(provider.GetRequiredService<IOutboxStorage>());
        Assert.IsType<PostgreSqlInboxStorage>(provider.GetRequiredService<IInboxStorage>());
    }

    private sealed class TestMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }
}
