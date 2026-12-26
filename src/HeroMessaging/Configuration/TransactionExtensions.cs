using System.Data;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Configuration;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Processing;
using HeroMessaging.Processing.Decorators;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Extension methods for configuring transaction management in HeroMessaging
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHeroMessagingBuilderForTransactions
{
    /// <summary>
    /// Adds transaction management to all message processors
    /// Requires IUnitOfWorkFactory to be registered in the service collection
    /// </summary>
    public static IHeroMessagingBuilder WithTransactions(
        this IHeroMessagingBuilder builder,
        IsolationLevel defaultIsolationLevel = IsolationLevel.ReadCommitted)
    {
        if (builder is not HeroMessagingBuilder heroBuilder)
        {
            throw new ArgumentException("Builder must be of type HeroMessagingBuilder", nameof(builder));
        }

        var services = heroBuilder.Services;
        services.TryAddSingleton<ITransactionExecutor, TransactionExecutor>();
        services.Replace(ServiceDescriptor.Singleton(new EventTransactionOptions(defaultIsolationLevel)));

        // Decorate command processor with transaction support
        services.Decorate<ICommandProcessor>((inner, serviceProvider) =>
            new TransactionCommandProcessorDecorator(
                inner,
                serviceProvider.GetRequiredService<ITransactionExecutor>(),
                defaultIsolationLevel));

        // Decorate query processor with transaction support (read-only transactions)
        services.Decorate<IQueryProcessor>((inner, serviceProvider) =>
            new TransactionQueryProcessorDecorator(
                inner,
                serviceProvider.GetRequiredService<ITransactionExecutor>()));

        // Decorate event bus with transaction support
        services.Decorate<IEventBus>((inner, serviceProvider) =>
            new TransactionEventBusDecorator(
                inner,
                serviceProvider.GetRequiredService<IUnitOfWorkFactory>(),
                serviceProvider.GetRequiredService<ILogger<TransactionEventBusDecorator>>(),
                defaultIsolationLevel));

        // Decorate outbox processor with transaction support
        services.Decorate<IOutboxProcessor>((inner, serviceProvider) =>
            new TransactionOutboxProcessorDecorator(
                inner,
                serviceProvider.GetRequiredService<ITransactionExecutor>(),
                defaultIsolationLevel));

        // Decorate inbox processor with transaction support
        services.Decorate<IInboxProcessor>((inner, serviceProvider) =>
            new TransactionInboxProcessorDecorator(
                inner,
                serviceProvider.GetRequiredService<ITransactionExecutor>(),
                defaultIsolationLevel));

        return builder;
    }

    /// <summary>
    /// Adds transaction management only to command processing
    /// Useful when you want transactions only for write operations
    /// </summary>
    public static IHeroMessagingBuilder WithCommandTransactions(
        this IHeroMessagingBuilder builder,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
    {
        if (builder is not HeroMessagingBuilder heroBuilder)
        {
            throw new ArgumentException("Builder must be of type HeroMessagingBuilder", nameof(builder));
        }

        var services = heroBuilder.Services;
        services.TryAddSingleton<ITransactionExecutor, TransactionExecutor>();

        services.Decorate<ICommandProcessor>((inner, serviceProvider) =>
            new TransactionCommandProcessorDecorator(
                inner,
                serviceProvider.GetRequiredService<ITransactionExecutor>(),
                isolationLevel));

        return builder;
    }

    /// <summary>
    /// Adds transaction management with custom isolation levels per processor type
    /// </summary>
    public static IHeroMessagingBuilder WithTransactions(
        this IHeroMessagingBuilder builder,
        TransactionConfiguration config)
    {
        if (builder is not HeroMessagingBuilder heroBuilder)
        {
            throw new ArgumentException("Builder must be of type HeroMessagingBuilder", nameof(builder));
        }

        var services = heroBuilder.Services;
        services.TryAddSingleton<ITransactionExecutor, TransactionExecutor>();

        if (config.CommandIsolationLevel.HasValue)
        {
            services.Decorate<ICommandProcessor>((inner, serviceProvider) =>
                new TransactionCommandProcessorDecorator(
                    inner,
                    serviceProvider.GetRequiredService<ITransactionExecutor>(),
                    config.CommandIsolationLevel.Value));
        }

        if (config.QueryIsolationLevel.HasValue)
        {
            services.Decorate<IQueryProcessor>((inner, serviceProvider) =>
                new TransactionQueryProcessorDecorator(
                    inner,
                    serviceProvider.GetRequiredService<ITransactionExecutor>()));
        }

        if (config.EventIsolationLevel.HasValue)
        {
            services.Replace(ServiceDescriptor.Singleton(new EventTransactionOptions(config.EventIsolationLevel.Value)));
            services.Decorate<IEventBus>((inner, serviceProvider) =>
                new TransactionEventBusDecorator(
                    inner,
                    serviceProvider.GetRequiredService<IUnitOfWorkFactory>(),
                    serviceProvider.GetRequiredService<ILogger<TransactionEventBusDecorator>>(),
                    config.EventIsolationLevel.Value));
        }

        if (config.OutboxIsolationLevel.HasValue)
        {
            services.Decorate<IOutboxProcessor>((inner, serviceProvider) =>
                new TransactionOutboxProcessorDecorator(
                    inner,
                    serviceProvider.GetRequiredService<ITransactionExecutor>(),
                    config.OutboxIsolationLevel.Value));
        }

        if (config.InboxIsolationLevel.HasValue)
        {
            services.Decorate<IInboxProcessor>((inner, serviceProvider) =>
                new TransactionInboxProcessorDecorator(
                    inner,
                    serviceProvider.GetRequiredService<ITransactionExecutor>(),
                    config.InboxIsolationLevel.Value));
        }

        return builder;
    }
}

/// <summary>
/// Configuration for transaction isolation levels per processor type
/// </summary>
public class TransactionConfiguration
{
    /// <summary>
    /// Gets or sets command isolation level.
    /// </summary>
    public IsolationLevel? CommandIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;
    /// <summary>
    /// Gets or sets query isolation level.
    /// </summary>
    public IsolationLevel? QueryIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;
    /// <summary>
    /// Gets or sets event isolation level.
    /// </summary>
    public IsolationLevel? EventIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;
    /// <summary>
    /// Gets or sets outbox isolation level.
    /// </summary>
    public IsolationLevel? OutboxIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;
    /// <summary>
    /// Gets or sets inbox isolation level.
    /// </summary>
    public IsolationLevel? InboxIsolationLevel { get; set; } = IsolationLevel.ReadCommitted;

    /// <summary>
    /// Creates a configuration for write operations only (commands, outbox, inbox)
    /// </summary>
    public static TransactionConfiguration WriteOperationsOnly()
    {
        return new TransactionConfiguration
        {
            CommandIsolationLevel = IsolationLevel.ReadCommitted,
            QueryIsolationLevel = null, // No transactions for reads
            EventIsolationLevel = IsolationLevel.ReadCommitted,
            OutboxIsolationLevel = IsolationLevel.ReadCommitted,
            InboxIsolationLevel = IsolationLevel.ReadCommitted
        };
    }

    /// <summary>
    /// Creates a configuration with serializable isolation for critical operations
    /// </summary>
    public static TransactionConfiguration Serializable()
    {
        return new TransactionConfiguration
        {
            CommandIsolationLevel = IsolationLevel.Serializable,
            QueryIsolationLevel = IsolationLevel.ReadCommitted,
            EventIsolationLevel = IsolationLevel.Serializable,
            OutboxIsolationLevel = IsolationLevel.Serializable,
            InboxIsolationLevel = IsolationLevel.Serializable
        };
    }
}
