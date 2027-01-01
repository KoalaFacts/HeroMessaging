#if NET6_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
#if NET8_0_OR_GREATER
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
#endif
using System.Reflection;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Plugins;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.ErrorHandling;
using HeroMessaging.Processing;
using HeroMessaging.Storage;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Configuration;
/// <summary>
/// Represents the hero messaging builder type.
/// </summary>

public class HeroMessagingBuilder : IHeroMessagingBuilder
{
    /// <summary>
    /// Gets services.
    /// </summary>
    public IServiceCollection Services { get; }
    private readonly List<Action<IServiceCollection>> _assemblyScanners = [];
    private readonly List<IMessagingPlugin> _plugins = [];
    private readonly ProcessingOptions _processingOptions = new();
    private readonly EventBusOptions _eventBusOptions = new();
    private readonly Action<IServiceCollection> _registerJsonSerializer;
    private readonly Action<IServiceCollection> _registerMediatorProcessors;
    private readonly Action<IServiceCollection> _registerEventBus;
    private readonly Action<IServiceCollection> _registerOutboxProcessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="HeroMessagingBuilder"/> class using dynamic JIT dispatch defaults.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Default HeroMessagingBuilder registers dynamic JIT processors and reflection-based JSON metadata. Use HeroMessagingBuilder.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Default HeroMessagingBuilder registers dynamic JIT processors and reflection-based JSON metadata. Use HeroMessagingBuilder.CreateAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public HeroMessagingBuilder(IServiceCollection services)
        : this(
            services,
            static s => s.AddSingleton<IJsonSerializer>(sp => new DefaultJsonSerializer(sp.GetRequiredService<DefaultBufferPoolManager>())),
            static s =>
            {
                s.AddSingleton<ICommandProcessor, CommandProcessor>();
                s.AddSingleton<IQueryProcessor, QueryProcessor>();
            },
            static s => s.AddSingleton<IEventBus, EventBus>(),
            static s => s.AddSingleton<IOutboxProcessor, OutboxProcessor>())
    {
    }

    private HeroMessagingBuilder(
        IServiceCollection services,
        Action<IServiceCollection> registerJsonSerializer,
        Action<IServiceCollection> registerMediatorProcessors,
        Action<IServiceCollection> registerEventBus,
        Action<IServiceCollection> registerOutboxProcessor)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        _registerJsonSerializer = registerJsonSerializer;
        _registerMediatorProcessors = registerMediatorProcessors;
        _registerEventBus = registerEventBus;
        _registerOutboxProcessor = registerOutboxProcessor;
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="HeroMessagingBuilder"/> using a source-generated <see cref="JsonSerializerContext"/>
    /// and generated-dispatch processors.
    /// </summary>
    public static HeroMessagingBuilder CreateAot(IServiceCollection services, JsonSerializerContext jsonContext)
    {
        ArgumentNullException.ThrowIfNull(jsonContext);
        return new HeroMessagingBuilder(
            services,
            s => s.AddSingleton<IJsonSerializer>(sp => new DefaultJsonSerializer(sp.GetRequiredService<DefaultBufferPoolManager>(), jsonContext)),
            static s =>
            {
                s.AddSingleton<ICommandProcessor>(sp => CommandProcessor.CreateAot(
                    sp,
                    sp.GetService<ILogger<CommandProcessor>>(),
                    sp.GetService<TimeProvider>(),
                    sp.GetService<ProcessingOptions>()));
                s.AddSingleton<IQueryProcessor>(sp => QueryProcessor.CreateAot(
                    sp,
                    sp.GetService<ILogger<QueryProcessor>>(),
                    sp.GetService<TimeProvider>()));
            },
            static s => s.AddSingleton<IEventBus>(sp => EventBus.CreateAot(
                sp,
                sp.GetService<ILogger<EventBus>>(),
                sp.GetService<EventBusOptions>())),
            static s => s.AddSingleton<IOutboxProcessor>(sp => OutboxProcessor.CreateAot(
                sp.GetRequiredService<IOutboxStorage>(),
                sp,
                sp.GetService<ILogger<OutboxProcessor>>() ?? NullLogger<OutboxProcessor>.Instance,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<HeroMessaging.Abstractions.Transport.IMessageTransport>(),
                sp.GetService<HeroMessaging.Abstractions.Serialization.IMessageSerializer>(),
                sp.GetService<ProcessingOptions>())));
    }

    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="HeroMessagingBuilder"/> using an explicit <see cref="IJsonTypeInfoResolver"/>
    /// and generated-dispatch processors.
    /// </summary>
    public static HeroMessagingBuilder CreateAot(IServiceCollection services, IJsonTypeInfoResolver typeInfoResolver)
    {
        ArgumentNullException.ThrowIfNull(typeInfoResolver);
        return new HeroMessagingBuilder(
            services,
            s => s.AddSingleton<IJsonSerializer>(sp => new DefaultJsonSerializer(sp.GetRequiredService<DefaultBufferPoolManager>(), typeInfoResolver)),
            static s =>
            {
                s.AddSingleton<ICommandProcessor>(sp => CommandProcessor.CreateAot(
                    sp,
                    sp.GetService<ILogger<CommandProcessor>>(),
                    sp.GetService<TimeProvider>(),
                    sp.GetService<ProcessingOptions>()));
                s.AddSingleton<IQueryProcessor>(sp => QueryProcessor.CreateAot(
                    sp,
                    sp.GetService<ILogger<QueryProcessor>>(),
                    sp.GetService<TimeProvider>()));
            },
            static s => s.AddSingleton<IEventBus>(sp => EventBus.CreateAot(
                sp,
                sp.GetService<ILogger<EventBus>>(),
                sp.GetService<EventBusOptions>())),
            static s => s.AddSingleton<IOutboxProcessor>(sp => OutboxProcessor.CreateAot(
                sp.GetRequiredService<IOutboxStorage>(),
                sp,
                sp.GetService<ILogger<OutboxProcessor>>() ?? NullLogger<OutboxProcessor>.Instance,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<HeroMessaging.Abstractions.Transport.IMessageTransport>(),
                sp.GetService<HeroMessaging.Abstractions.Serialization.IMessageSerializer>(),
                sp.GetService<ProcessingOptions>())));
    }
#endif

    private bool _withMediator;
    private bool _withEventBus;
    private bool _withQueues;
    /// <summary>
    /// Represents with outbox.
    /// </summary>
    private bool _withOutbox;
    private bool _withInbox;
    /// <summary>
    /// Executes with mediator.
    /// </summary>

    public IHeroMessagingBuilder WithMediator()
    {
        _withMediator = true;
        return this;
    }
    /// <summary>
    /// Executes with event bus.
    /// </summary>

    public IHeroMessagingBuilder WithEventBus()
    {
        _withEventBus = true;
        return this;
    }
    /// <summary>
    /// Enables the event bus with explicit capacity and concurrency settings.
    /// </summary>
    public IHeroMessagingBuilder WithEventBus(Action<EventBusOptions> configure)
    {
        CompatibilityHelpers.ThrowIfNull(configure);
        configure(_eventBusOptions);
        return WithEventBus();
    }
    /// <summary>
    /// Executes with queues.
    /// </summary>

    public IHeroMessagingBuilder WithQueues()
    {
        _withQueues = true;
        return this;
    }
    /// <summary>
    /// Executes with outbox.
    /// </summary>

    public IHeroMessagingBuilder WithOutbox()
    {
        _withOutbox = true;
        return this;
    }
    /// <summary>
    /// Executes with inbox.
    /// </summary>

    public IHeroMessagingBuilder WithInbox()
    {
        _withInbox = true;
        return this;
    }
    /// <summary>
    /// Executes use in memory storage.
    /// </summary>

    public IHeroMessagingBuilder UseInMemoryStorage()
    {
        Services.AddSingleton<IMessageStorage, InMemoryMessageStorage>();
        Services.AddSingleton<IOutboxStorage, InMemoryOutboxStorage>();
        Services.AddSingleton<IInboxStorage, InMemoryInboxStorage>();
        Services.AddSingleton<IQueueStorage, InMemoryQueueStorage>();
        return this;
    }
    /// <summary>
    /// Executes with error handling.
    /// </summary>

    public IHeroMessagingBuilder WithErrorHandling()
    {
        Services.AddSingleton<IDeadLetterQueue, InMemoryDeadLetterQueue>();
        Services.AddSingleton<IErrorHandler, DefaultErrorHandler>();
        return this;
    }
    /// <summary>
    /// Executes use storage.
    /// </summary>

#if NET6_0_OR_GREATER
    public IHeroMessagingBuilder UseStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStorage>() where TStorage : class, IMessageStorage
#else
    public IHeroMessagingBuilder UseStorage<TStorage>() where TStorage : class, IMessageStorage
#endif
    {
        Services.AddSingleton<IMessageStorage, TStorage>();
        return this;
    }
    /// <summary>
    /// Executes use storage.
    /// </summary>

    public IHeroMessagingBuilder UseStorage(IMessageStorage storage)
    {
        Services.AddSingleton(storage);
        return this;
    }
    /// <summary>
    /// Executes scan assembly.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public IHeroMessagingBuilder ScanAssembly(Assembly assembly)
    {
        _assemblyScanners.Add(services => RegisterHandlersFromAssembly(services, assembly));
        return this;
    }
    /// <summary>
    /// Executes scan assemblies.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public IHeroMessagingBuilder ScanAssemblies(params IEnumerable<Assembly> assemblies)
    {
        foreach (var assembly in assemblies)
        {
            ScanAssembly(assembly);
        }

        return this;
    }
    /// <summary>
    /// Executes configure processing.
    /// </summary>

    public IHeroMessagingBuilder ConfigureProcessing(Action<ProcessingOptions> configure)
    {
        configure(_processingOptions);
        return this;
    }
    /// <summary>
    /// Executes add plugin.
    /// </summary>

#if NET6_0_OR_GREATER
    public IHeroMessagingBuilder AddPlugin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPlugin>() where TPlugin : class, IMessagingPlugin
#else
    public IHeroMessagingBuilder AddPlugin<TPlugin>() where TPlugin : class, IMessagingPlugin
#endif
    {
        Services.AddSingleton<IMessagingPlugin, TPlugin>();
        return this;
    }
    /// <summary>
    /// Executes add plugin.
    /// </summary>

#if NET6_0_OR_GREATER
    public IHeroMessagingBuilder AddPlugin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TPlugin>(Action<TPlugin> configure) where TPlugin : class, IMessagingPlugin
#else
    public IHeroMessagingBuilder AddPlugin<TPlugin>(Action<TPlugin> configure) where TPlugin : class, IMessagingPlugin
#endif
    {
        var plugin = Activator.CreateInstance<TPlugin>();
        configure(plugin);
        Services.AddSingleton<IMessagingPlugin>(plugin);
        return this;
    }
    /// <summary>
    /// Executes add plugin.
    /// </summary>

    public IHeroMessagingBuilder AddPlugin(IMessagingPlugin plugin)
    {
        _plugins.Add(plugin);
        Services.AddSingleton(plugin);
        return this;
    }
    /// <summary>
    /// Executes development.
    /// </summary>

    public IHeroMessagingBuilder Development()
    {
        UseInMemoryStorage();
        WithMediator();
        WithEventBus();
        return this;
    }
    /// <summary>
    /// Executes production.
    /// </summary>

    public IHeroMessagingBuilder Production(string connectionString)
    {
        WithMediator();
        WithEventBus();
        WithQueues();
        WithOutbox();
        WithInbox();
        return this;
    }
    /// <summary>
    /// Executes microservice.
    /// </summary>

    public IHeroMessagingBuilder Microservice(string connectionString)
    {
        WithEventBus();
        WithOutbox();
        WithInbox();
        ConfigureProcessing(options =>
        {
            options.SequentialProcessing = false;
            options.MaxConcurrency = Environment.ProcessorCount * 2;
        });
        return this;
    }
    /// <summary>
    /// Executes discover plugins.
    /// </summary>

    public IHeroMessagingBuilder DiscoverPlugins()
    {
        // Discover plugins from the current app domain
        return DiscoverPlugins(AppDomain.CurrentDomain.BaseDirectory);
    }
    /// <summary>
    /// Executes discover plugins.
    /// </summary>

    public IHeroMessagingBuilder DiscoverPlugins(string directory)
    {
        // This would be implemented with the plugin discovery system
        // For now, it's a placeholder
        return this;
    }
    /// <summary>
    /// Executes discover plugins.
    /// </summary>

    public IHeroMessagingBuilder DiscoverPlugins(Assembly assembly)
    {
        // This would scan the assembly for plugins
        // For now, it's a placeholder
        return this;
    }
    /// <summary>
    /// Executes build.
    /// </summary>

    public IServiceCollection Build()
    {
        // Register TimeProvider if not already registered
        if (!Services.Any(s => s.ServiceType == typeof(TimeProvider)))
        {
            Services.AddSingleton(TimeProvider.System);
        }

        // Register core utilities for JSON serialization and buffer pooling
        if (!Services.Any(s => s.ServiceType == typeof(DefaultBufferPoolManager)))
        {
            Services.AddSingleton<DefaultBufferPoolManager>();
        }

        if (!Services.Any(s => s.ServiceType == typeof(IJsonSerializer)))
        {
            _registerJsonSerializer(Services);
        }

        Services.AddSingleton(_processingOptions);

        // The Inbox, Outbox and queue processors dispatch persisted messages to local handlers
        // through IHeroMessaging, which needs the command, query and event processors.
        var dispatchesPersistedMessages = _withInbox || _withOutbox || _withQueues;

        if (_withMediator || dispatchesPersistedMessages)
        {
            _registerMediatorProcessors(Services);
        }

        if (_withEventBus || dispatchesPersistedMessages)
        {
            // Register the pipeline-based EventBus
            Services.AddSingleton(_eventBusOptions);
            _registerEventBus(Services);

            // Register pipeline services
            Services.AddMessageProcessingPipeline();
        }

        if (_withQueues)
        {
            Services.AddSingleton<IQueueProcessor, QueueProcessor>();
        }

        if (_withOutbox)
        {
            _registerOutboxProcessor(Services);
            Services.AddHostedService<OutboxHostedService>();
        }

        if (_withInbox)
        {
            Services.AddSingleton<IInboxProcessor, InboxProcessor>();
            Services.AddHostedService<InboxHostedService>();
        }

        Services.AddSingleton<IHeroMessaging, HeroMessagingService>();

        RegisterHandlers();

        foreach (var plugin in _plugins)
        {
            plugin.Configure(Services);
        }

        // Register configuration validator
        Services.AddSingleton<IConfigurationValidator>(sp =>
            new ConfigurationValidator(Services, sp.GetService<ILogger<ConfigurationValidator>>()));

        return Services;
    }

    private void RegisterHandlers()
    {
        foreach (var scanner in _assemblyScanners)
        {
            scanner(Services);
        }
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    private static void RegisterHandlersFromAssembly(IServiceCollection services, Assembly assembly)
    {
        var handlerTypes = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => t.GetInterfaces().Any(i =>
                i.IsGenericType && (
                    i.GetGenericTypeDefinition() == typeof(ICommandHandler<>) ||
                    i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>) ||
                    i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>) ||
                    i.GetGenericTypeDefinition() == typeof(IEventHandler<>)
                )))
            .ToList();

        foreach (var handlerType in handlerTypes)
        {
            var interfaces = handlerType.GetInterfaces()
                .Where(i => i.IsGenericType && (
                    i.GetGenericTypeDefinition() == typeof(ICommandHandler<>) ||
                    i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>) ||
                    i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>) ||
                    i.GetGenericTypeDefinition() == typeof(IEventHandler<>)
                ));

            foreach (var @interface in interfaces)
            {
                services.AddTransient(@interface, handlerType);
            }
        }
    }
}
