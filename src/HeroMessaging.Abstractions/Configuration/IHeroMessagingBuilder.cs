#if NET6_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Plugins;
using HeroMessaging.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Fluent builder for configuring HeroMessaging services.
/// </summary>
public interface IHeroMessagingBuilder
{
    /// <summary>
    /// Gets the service collection for direct service registration.
    /// </summary>
    IServiceCollection Services { get; }

    /// <summary>
    /// Enables the mediator pattern for command and query processing.
    /// </summary>
    IHeroMessagingBuilder WithMediator();

    /// <summary>
    /// Enables the event bus for publish/subscribe messaging.
    /// </summary>
    IHeroMessagingBuilder WithEventBus();

#if !NETSTANDARD2_0
    /// <summary>
    /// Enables the event bus and configures its in-process capacity limits.
    /// </summary>
    /// <param name="configure">Configuration action for event bus options.</param>
    IHeroMessagingBuilder WithEventBus(Action<EventBusOptions> configure)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(configure);
#else
        if (configure is null)
        {
            throw new ArgumentNullException(nameof(configure));
        }
#endif
        var options = new EventBusOptions();
        configure(options);
        Services.AddSingleton(options);
        return WithEventBus();
    }
#endif

    /// <summary>
    /// Enables queue-based message processing.
    /// </summary>
    /// <remarks>Also registers the command, query and event processors that hand queued messages to their handlers, so <see cref="WithMediator"/> and <see cref="WithEventBus()"/> are optional.</remarks>
    IHeroMessagingBuilder WithQueues();

    /// <summary>
    /// Enables outbox pattern for reliable message publishing.
    /// </summary>
    /// <remarks>Also registers the command, query and event processors that hand local Outbox messages to their handlers, so <see cref="WithMediator"/> and <see cref="WithEventBus()"/> are optional.</remarks>
    IHeroMessagingBuilder WithOutbox();

    /// <summary>
    /// Enables inbox pattern for idempotent message processing.
    /// </summary>
    /// <remarks>Also registers the command, query and event processors that hand Inbox messages to their handlers, so <see cref="WithMediator"/> and <see cref="WithEventBus()"/> are optional.</remarks>
    IHeroMessagingBuilder WithInbox();

    /// <summary>
    /// Configures error handling including retries and dead letter queues.
    /// </summary>
    IHeroMessagingBuilder WithErrorHandling();

    /// <summary>
    /// Uses in-memory storage for development and testing.
    /// </summary>
    IHeroMessagingBuilder UseInMemoryStorage();

    /// <summary>
    /// Uses a custom storage implementation.
    /// </summary>
    /// <typeparam name="TStorage">The storage implementation type</typeparam>
#if NET6_0_OR_GREATER
    IHeroMessagingBuilder UseStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage>() where TStorage : class, IMessageStorage;
#else
    IHeroMessagingBuilder UseStorage<TStorage>() where TStorage : class, IMessageStorage;
#endif

    /// <summary>
    /// Uses a specific storage instance.
    /// </summary>
    /// <param name="storage">The storage instance to use</param>
    IHeroMessagingBuilder UseStorage(IMessageStorage storage);

    /// <summary>
    /// Scans an assembly for message handlers and registers them.
    /// </summary>
    /// <param name="assembly">The assembly to scan</param>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    IHeroMessagingBuilder ScanAssembly(Assembly assembly);

    /// <summary>
    /// Scans multiple assemblies for message handlers and registers them.
    /// </summary>
    /// <param name="assemblies">The assemblies to scan</param>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    IHeroMessagingBuilder ScanAssemblies(params IEnumerable<Assembly> assemblies);

    /// <summary>
    /// Configures message processing options.
    /// </summary>
    /// <param name="configure">Configuration action for processing options</param>
    IHeroMessagingBuilder ConfigureProcessing(Action<ProcessingOptions> configure);

    /// <summary>
    /// Adds a messaging plugin.
    /// </summary>
    /// <typeparam name="TPlugin">The plugin type</typeparam>
#if NET6_0_OR_GREATER
    IHeroMessagingBuilder AddPlugin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPlugin>() where TPlugin : class, IMessagingPlugin;
#else
    IHeroMessagingBuilder AddPlugin<TPlugin>() where TPlugin : class, IMessagingPlugin;
#endif

    /// <summary>
    /// Adds a specific plugin instance.
    /// </summary>
    /// <param name="plugin">The plugin instance</param>
    IHeroMessagingBuilder AddPlugin(IMessagingPlugin plugin);

    /// <summary>
    /// Adds and configures a messaging plugin.
    /// </summary>
    /// <typeparam name="TPlugin">The plugin type</typeparam>
    /// <param name="configure">Configuration action for the plugin</param>
#if NET6_0_OR_GREATER
    IHeroMessagingBuilder AddPlugin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TPlugin>(Action<TPlugin> configure) where TPlugin : class, IMessagingPlugin;
#else
    IHeroMessagingBuilder AddPlugin<TPlugin>(Action<TPlugin> configure) where TPlugin : class, IMessagingPlugin;
#endif

    /// <summary>
    /// Discovers and loads plugins from the default location.
    /// </summary>
    IHeroMessagingBuilder DiscoverPlugins();

    /// <summary>
    /// Discovers and loads plugins from a specific directory.
    /// </summary>
    /// <param name="directory">The directory to search for plugins</param>
    IHeroMessagingBuilder DiscoverPlugins(string directory);

    /// <summary>
    /// Discovers and loads plugins from a specific assembly.
    /// </summary>
    /// <param name="assembly">The assembly to search for plugins</param>
    IHeroMessagingBuilder DiscoverPlugins(Assembly assembly);

    /// <summary>
    /// Configures for development environment with in-memory storage.
    /// </summary>
    IHeroMessagingBuilder Development();

    /// <summary>
    /// Configures for production environment with persistent storage.
    /// </summary>
    /// <param name="connectionString">The database connection string</param>
    IHeroMessagingBuilder Production(string connectionString);

    /// <summary>
    /// Configures for microservice environment with distributed messaging.
    /// </summary>
    /// <param name="connectionString">The message broker connection string</param>
    IHeroMessagingBuilder Microservice(string connectionString);

    /// <summary>
    /// Builds and returns the configured service collection.
    /// </summary>
    IServiceCollection Build();
}

/// <summary>
/// Configuration options for message processing.
/// </summary>
public class ProcessingOptions
{
    /// <summary>
    /// Maximum number of external Outbox deliveries in flight per processor. Default: 4.
    /// Actual parallel execution is also bounded by the processor's worker count.
    /// </summary>
    public int ExternalOutboxMaxConcurrency { get; set; } = 4;

    /// <summary>
    /// Maximum number of concurrent message processors. Default: CPU count.
    /// </summary>
    public int MaxConcurrency { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Whether to process commands sequentially one at a time. Default: <see langword="false"/> (concurrent execution).
    /// Set to <see langword="true"/> to enforce single-at-a-time serialized command execution.
    /// </summary>
    public bool SequentialProcessing { get; set; } = false;

    /// <summary>
    /// Maximum number of commands executing concurrently when <see cref="SequentialProcessing"/> is <see langword="false"/>.
    /// When <see langword="null"/>, command concurrency is unbounded (zero lock overhead). Must be greater than zero when specified.
    /// </summary>
    public int? CommandMaxConcurrency { get; set; }

    /// <summary>
    /// Timeout for processing a single message. Default: 5 minutes.
    /// </summary>
    public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum number of retry attempts for failed messages. Default: 3.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Delay between retry attempts. Default: 1 second.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether to enable circuit breaker pattern. Default: true.
    /// </summary>
    public bool EnableCircuitBreaker { get; set; } = true;

    /// <summary>
    /// Number of failures before circuit breaker opens. Default: 5.
    /// </summary>
    public int CircuitBreakerThreshold { get; set; } = 5;

    /// <summary>
    /// Duration the circuit breaker stays open. Default: 1 minute.
    /// </summary>
    public TimeSpan CircuitBreakerTimeout { get; set; } = TimeSpan.FromMinutes(1);
}

#if NETSTANDARD2_0
/// <summary>
/// Compatibility extensions for <see cref="IHeroMessagingBuilder"/> on <c>netstandard2.0</c>,
/// which does not support default interface implementations.
/// </summary>
public static class HeroMessagingBuilderNetStandardExtensions
{
    /// <summary>
    /// Enables the event bus and configures its in-process capacity limits.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Configuration action for event bus options.</param>
    public static IHeroMessagingBuilder WithEventBus(this IHeroMessagingBuilder builder, Action<EventBusOptions> configure)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (configure is null)
        {
            throw new ArgumentNullException(nameof(configure));
        }

        var options = new EventBusOptions();
        configure(options);
        builder.Services.AddSingleton(options);
        return builder.WithEventBus();
    }
}
#endif
