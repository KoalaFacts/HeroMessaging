#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Plugins;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Configuration; // For builder implementations
using HeroMessaging.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration; // Matching target interface namespace

/// <summary>
/// Extension methods for HeroMessaging builder to support both automatic discovery and manual configuration
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHeroMessagingBuilder
{
    /// <summary>
    /// Automatically discover and register all plugins in the current AppDomain
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Plugin discovery scans assemblies via reflection and is not compatible with NativeAOT. Register plugins explicitly via AddPlugin<TPlugin>() instead.")]
#endif
    public static IHeroMessagingBuilder AddPluginsFromDiscovery(this IHeroMessagingBuilder builder)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        var services = builder.Build();

        // Register plugin infrastructure
        services.AddSingleton<IPluginRegistry, PluginRegistry>();
        services.AddSingleton<IPluginDiscovery, PluginDiscovery>();
        services.AddSingleton<IPluginLoader, PluginLoader>();

        // Register a hosted service that will discover and register plugins at startup
        services.AddSingleton<PluginDiscoveryService>();

        return builder;
    }

    /// <summary>
    /// Configure storage with a dedicated builder
    /// </summary>
    public static IHeroMessagingBuilder ConfigureStorage(
        this IHeroMessagingBuilder builder,
        Action<IStorageBuilder> configure)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));
        var storageBuilder = new StorageBuilder(builder.Build());
        configure(storageBuilder);
        return builder;
    }

    /// <summary>
    /// Configure serialization with a dedicated builder
    /// </summary>
    public static IHeroMessagingBuilder ConfigureSerialization(
        this IHeroMessagingBuilder builder,
        Action<ISerializationBuilder> configure)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));
        var serializationBuilder = new SerializationBuilder(builder.Build());
        configure(serializationBuilder);
        return builder;
    }

    /// <summary>
    /// Configure observability with a dedicated builder
    /// </summary>
    public static IHeroMessagingBuilder ConfigureObservability(
        this IHeroMessagingBuilder builder,
        Action<IObservabilityBuilder> configure)
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));
        var observabilityBuilder = new ObservabilityBuilder(builder.Build());
        configure(observabilityBuilder);
        return builder;
    }
}
