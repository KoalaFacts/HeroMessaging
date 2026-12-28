using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Storage.SqlServer.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class SqlServerMessageTypeResolverTests
{
    private const string ConnectionString = "Server=127.0.0.1,1;Database=RegistrationOnly;Integrated Security=true;Connect Timeout=1";

    [Fact]
    public void UseSqlServer_WithOptionsResolver_ConstructsStorageProviders()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<TestMessage>("sql.test.v1");
        var options = new SqlServerStorageOptions
        {
            ConnectionString = ConnectionString,
            AutoCreateTables = false,
            MessageTypeResolver = resolver
        };

        var builder = new ServiceCollection().AddHeroMessaging();
        builder.UseSqlServer(options);

        using var provider = builder.Build().BuildServiceProvider();
        Assert.Same(resolver, provider.GetRequiredService<SqlServerStorageOptions>().MessageTypeResolver);
        Assert.IsType<SqlServerMessageStorage>(provider.GetRequiredService<IMessageStorage>());
        Assert.IsType<SqlServerOutboxStorage>(provider.GetRequiredService<IOutboxStorage>());
    }

    [Fact]
    public void UseSqlServer_WithDiRegisteredResolver_ConstructsStorageProviders()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<TestMessage>("sql.di.v1");
        var services = new ServiceCollection();
        services.AddSingleton<IMessageTypeResolver>(resolver);
        var builder = services.AddHeroMessaging();
        builder.UseSqlServer(new SqlServerStorageOptions
        {
            ConnectionString = ConnectionString,
            AutoCreateTables = false
        });

        using var provider = builder.Build().BuildServiceProvider();
        Assert.Same(resolver, provider.GetRequiredService<IMessageTypeResolver>());
        Assert.IsType<SqlServerMessageStorage>(provider.GetRequiredService<IMessageStorage>());
        Assert.IsType<SqlServerOutboxStorage>(provider.GetRequiredService<IOutboxStorage>());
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
