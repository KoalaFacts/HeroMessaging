#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Sagas;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Storage.SqlServer;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Extension methods for SQL Server storage registration
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHeroMessagingBuilderForSqlServer
{
    /// <summary>
    /// Use SQL Server for all storage needs with default options
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UseSqlServerAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UseSqlServer(this IHeroMessagingBuilder builder, string connectionString)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(connectionString);

        var options = new SqlServerStorageOptions { ConnectionString = connectionString };
        return UseSqlServer(builder, options);
    }

    /// <summary>
    /// Use SQL Server for all storage needs with custom options
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UseSqlServerAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UseSqlServer(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;

        services.AddSingleton(options);
        services.AddSingleton<IMessageStorage>(sp => new SqlServerMessageStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        services.AddSingleton<IOutboxStorage>(sp => new SqlServerOutboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        services.AddSingleton<IDeadLetterQueue>(sp => new SqlServerDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));

        return builder;
    }

    /// <summary>
    /// Use SQL Server for all storage with configuration action
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UseSqlServerAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UseSqlServer(this IHeroMessagingBuilder builder, string connectionString, Action<SqlServerStorageOptions> configure)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(connectionString);
        SqlServerCompat.ThrowIfNull(configure);

        var options = new SqlServerStorageOptions { ConnectionString = connectionString };
        configure(options);
        return UseSqlServer(builder, options);
    }

    /// <summary>
    /// NativeAOT-compatible SQL Server registration requiring an explicit <see cref="IMessageTypeResolver"/>
    /// (via <see cref="SqlServerStorageOptions.MessageTypeResolver"/> or DI, such as <c>AddGeneratedMessageTypeResolver()</c>).
    /// </summary>
    public static IHeroMessagingBuilder UseSqlServerAot(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;

        services.AddSingleton(options);
        services.AddSingleton<IMessageStorage>(sp => SqlServerMessageStorage.CreateAot(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), options.MessageTypeResolver ?? sp.GetRequiredService<IMessageTypeResolver>()));
        services.AddSingleton<IOutboxStorage>(sp => SqlServerOutboxStorage.CreateAot(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), options.MessageTypeResolver ?? sp.GetRequiredService<IMessageTypeResolver>()));
        services.AddSingleton<IDeadLetterQueue>(sp => new SqlServerDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));

        return builder;
    }

    /// <summary>
    /// Use SQL Server for message storage only
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UseSqlServerAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UseSqlServerMessageStorage(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;
        services.AddSingleton<IMessageStorage>(sp => new SqlServerMessageStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        return builder;
    }

    /// <summary>
    /// Use SQL Server for outbox pattern
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback message type resolution uses Type.GetType(string). Use UseSqlServerAot(...) with AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder UseSqlServerOutbox(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;
        services.AddSingleton<IOutboxStorage>(sp => new SqlServerOutboxStorage(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>(), sp.GetService<IMessageTypeResolver>()));
        return builder;
    }

    /// <summary>
    /// Use SQL Server for dead letter queue
    /// </summary>
    public static IHeroMessagingBuilder UseSqlServerDeadLetterQueue(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;
        services.AddSingleton<IDeadLetterQueue>(sp => new SqlServerDeadLetterQueue(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));
        return builder;
    }

    /// <summary>
    /// Use SQL Server for saga repository
    /// </summary>
    public static IHeroMessagingBuilder UseSqlServerSagaRepository<TSaga>(this IHeroMessagingBuilder builder, SqlServerStorageOptions options)
        where TSaga : class, ISaga
    {
        SqlServerCompat.ThrowIfNull(builder);
        SqlServerCompat.ThrowIfNull(options);
        var services = builder.Services;
        services.AddSingleton<ISagaRepository<TSaga>>(sp => new SqlServerSagaRepository<TSaga>(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>()));
        return builder;
    }

    /// <summary>
    /// Use SQL Server for saga repository with default options from builder
    /// </summary>
    public static IHeroMessagingBuilder UseSqlServerSagaRepository<TSaga>(this IHeroMessagingBuilder builder)
        where TSaga : class, ISaga
    {
        SqlServerCompat.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddSingleton<ISagaRepository<TSaga>>(sp =>
        {
            var options = sp.GetRequiredService<SqlServerStorageOptions>();
            return new SqlServerSagaRepository<TSaga>(options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IJsonSerializer>());
        });
        return builder;
    }
}
