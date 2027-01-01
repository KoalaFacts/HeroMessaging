#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Sagas;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Storage.PostgreSql;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Extension methods for PostgreSQL storage registration
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHeroMessagingBuilderForPostgreSql
{
    /// <summary>
    /// Use PostgreSQL for all storage needs with default options
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSql(this IHeroMessagingBuilder builder, string connectionString)
    {
        var options = new PostgreSqlStorageOptions { ConnectionString = connectionString };
        return UsePostgreSql(builder, options);
    }

    /// <summary>
    /// Use PostgreSQL for all storage needs with custom options
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSql(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        var services = builder.Services;

        services.AddSingleton(options);
        services.AddSingleton<IMessageStorage>(sp => new PostgreSqlMessageStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        services.AddSingleton<IOutboxStorage>(sp => new PostgreSqlOutboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), null, null, null, sp.GetService<IMessageTypeResolver>()));
        services.AddSingleton<IInboxStorage>(sp => new PostgreSqlInboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), null, null, null, sp.GetService<IMessageTypeResolver>()));
        services.AddSingleton<IDeadLetterQueue>(sp => new PostgreSqlDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));

        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for all storage with configuration action
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSql(this IHeroMessagingBuilder builder, string connectionString, Action<PostgreSqlStorageOptions> configure)
    {
        var options = new PostgreSqlStorageOptions { ConnectionString = connectionString };
        configure(options);
        return UsePostgreSql(builder, options);
    }

    /// <summary>
    /// NativeAOT-compatible PostgreSQL registration requiring an explicit <see cref="IMessageTypeResolver"/>
    /// (via <see cref="PostgreSqlStorageOptions.MessageTypeResolver"/> or DI, such as <c>AddGeneratedMessageTypeResolver()</c>).
    /// </summary>
    public static IHeroMessagingBuilder UsePostgreSqlAot(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));
        var services = builder.Services;

        services.AddSingleton(options);
        services.AddSingleton<IMessageStorage>(sp => PostgreSqlMessageStorage.CreateAot(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), options.MessageTypeResolver ?? sp.GetRequiredService<IMessageTypeResolver>()));
        services.AddSingleton<IOutboxStorage>(sp => PostgreSqlOutboxStorage.CreateAot(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), options.MessageTypeResolver ?? sp.GetRequiredService<IMessageTypeResolver>()));
        services.AddSingleton<IInboxStorage>(sp => PostgreSqlInboxStorage.CreateAot(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), options.MessageTypeResolver ?? sp.GetRequiredService<IMessageTypeResolver>()));
        services.AddSingleton<IDeadLetterQueue>(sp => new PostgreSqlDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));

        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for message storage only
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSqlMessageStorage(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        var services = builder.Services;
        services.AddSingleton<IMessageStorage>(sp => new PostgreSqlMessageStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for outbox pattern
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSqlOutbox(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        var services = builder.Services;
        services.AddSingleton<IOutboxStorage>(sp => new PostgreSqlOutboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), null, null, null, sp.GetService<IMessageTypeResolver>()));
        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for the durable inbox pattern.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UsePostgreSqlAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UsePostgreSqlInbox(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        builder.Services.AddSingleton<IInboxStorage>(sp => new PostgreSqlInboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), null, null, null, sp.GetService<IMessageTypeResolver>()));
        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for dead letter queue
    /// </summary>
    public static IHeroMessagingBuilder UsePostgreSqlDeadLetterQueue(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
    {
        var services = builder.Services;
        services.AddSingleton<IDeadLetterQueue>(sp => new PostgreSqlDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));
        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for saga repository
    /// </summary>
    public static IHeroMessagingBuilder UsePostgreSqlSagaRepository<TSaga>(this IHeroMessagingBuilder builder, PostgreSqlStorageOptions options)
        where TSaga : class, ISaga
    {
        var services = builder.Services;
        services.AddSingleton<ISagaRepository<TSaga>>(sp => new PostgreSqlSagaRepository<TSaga>(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));
        return builder;
    }

    /// <summary>
    /// Use PostgreSQL for saga repository with default options from builder
    /// </summary>
    public static IHeroMessagingBuilder UsePostgreSqlSagaRepository<TSaga>(this IHeroMessagingBuilder builder)
        where TSaga : class, ISaga
    {
        var services = builder.Services;
        services.AddSingleton<ISagaRepository<TSaga>>(sp =>
        {
            var options = sp.GetRequiredService<PostgreSqlStorageOptions>();
            return new PostgreSqlSagaRepository<TSaga>(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>());
        });
        return builder;
    }
}
