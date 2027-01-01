#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for IServiceCollection to configure HeroMessaging
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIServiceCollectionForHeroMessaging
{
    /// <summary>
    /// Adds HeroMessaging services to the dependency injection container
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The HeroMessaging builder for fluent configuration</returns>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static IHeroMessagingBuilder AddHeroMessaging(this IServiceCollection services)
    {
        if (services == null) throw new ArgumentNullException(nameof(services));
        return new HeroMessagingBuilder(services);
    }

    /// <summary>
    /// Adds HeroMessaging services with configuration action
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="configure">Configuration action</param>
    /// <returns>The service collection for chaining</returns>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static IServiceCollection AddHeroMessaging(
        this IServiceCollection services,
        Action<IHeroMessagingBuilder> configure)
    {
        if (services == null) throw new ArgumentNullException(nameof(services));
        if (configure == null) throw new ArgumentNullException(nameof(configure));
        var builder = new HeroMessagingBuilder(services);
        configure(builder);
        builder.Build();
        return services;
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Adds NativeAOT-compatible HeroMessaging services using a source-generated <see cref="JsonSerializerContext"/>.
    /// Pair with <c>services.AddGeneratedHandlers()</c> and <c>services.AddGeneratedAotMetadata()</c>.
    /// </summary>
    public static IServiceCollection AddHeroMessagingAot(
        this IServiceCollection services,
        JsonSerializerContext jsonContext,
        Action<IHeroMessagingBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(jsonContext);
        var builder = HeroMessagingBuilder.CreateAot(services, jsonContext);
        configure?.Invoke(builder);
        builder.Build();
        return services;
    }

    /// <summary>
    /// Adds NativeAOT-compatible HeroMessaging services using an explicit <see cref="IJsonTypeInfoResolver"/>.
    /// Pair with <c>services.AddGeneratedHandlers()</c> and <c>services.AddGeneratedAotMetadata()</c>.
    /// </summary>
    public static IServiceCollection AddHeroMessagingAot(
        this IServiceCollection services,
        IJsonTypeInfoResolver typeInfoResolver,
        Action<IHeroMessagingBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(typeInfoResolver);
        var builder = HeroMessagingBuilder.CreateAot(services, typeInfoResolver);
        configure?.Invoke(builder);
        builder.Build();
        return services;
    }
#endif

    /// <summary>
    /// Adds HeroMessaging with minimal configuration for development
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IServiceCollection AddHeroMessagingDevelopment(
        this IServiceCollection services,
        params IEnumerable<Assembly> assemblies)
    {
        if (assemblies == null) throw new ArgumentNullException(nameof(assemblies));
        return services.AddHeroMessaging(builder => builder
            .Development()
            .UseInMemoryStorage()
            .WithErrorHandling()
            .ScanAssemblies(assemblies)
        );
    }

    /// <summary>
    /// Adds HeroMessaging with production configuration
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IServiceCollection AddHeroMessagingProduction(
        this IServiceCollection services,
        string connectionString,
        params IEnumerable<Assembly> assemblies)
    {
        return services.AddHeroMessaging(builder => builder
            .Production(connectionString)
            .WithErrorHandling()
            .ScanAssemblies(assemblies)
        );
    }

    /// <summary>
    /// Adds HeroMessaging with microservice configuration
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IServiceCollection AddHeroMessagingMicroservice(
        this IServiceCollection services,
        string connectionString,
        params IEnumerable<Assembly> assemblies)
    {
        return services.AddHeroMessaging(builder => builder
            .Microservice(connectionString)
            .WithErrorHandling()
            .ScanAssemblies(assemblies)
        );
    }

    /// <summary>
    /// Adds HeroMessaging with custom configuration
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IServiceCollection AddHeroMessagingCustom(
        this IServiceCollection services,
        Action<IHeroMessagingBuilder> configure,
        params IEnumerable<Assembly> assemblies)
    {
        if (services == null) throw new ArgumentNullException(nameof(services));
        if (configure == null) throw new ArgumentNullException(nameof(configure));
        return services.AddHeroMessaging(builder =>
        {
            builder.ScanAssemblies(assemblies);
            configure(builder);
        });
    }
}

/// <summary>
/// Extension methods for IHostBuilder to configure HeroMessaging
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHostBuilderForHeroMessaging
{
    /// <summary>
    /// Configures HeroMessaging services in the host builder
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Default AddHeroMessaging registers dynamic JIT processors and reflection-based JSON metadata. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
#endif
    public static IHostBuilder UseHeroMessaging(
        this IHostBuilder hostBuilder,
        Action<IHeroMessagingBuilder> configure)
    {
        return hostBuilder.ConfigureServices((context, services) =>
        {
            services.AddHeroMessaging(configure);
        });
    }

    /// <summary>
    /// Configures HeroMessaging for development
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IHostBuilder UseHeroMessagingDevelopment(
        this IHostBuilder hostBuilder,
        params IEnumerable<Assembly> assemblies)
    {
        return hostBuilder.ConfigureServices((context, services) =>
        {
            services.AddHeroMessagingDevelopment(assemblies);
        });
    }

    /// <summary>
    /// Configures HeroMessaging for production
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Assembly scanning and default HeroMessagingBuilder require dynamic code generation. Use AddHeroMessagingAot(...) with AddGeneratedHandlers() for NativeAOT.")]
    [RequiresUnreferencedCode("Assembly scanning uses reflection and is not compatible with NativeAOT. Use AddGeneratedHandlers() from HeroMessaging.SourceGenerators instead.")]
#endif
    public static IHostBuilder UseHeroMessagingProduction(
        this IHostBuilder hostBuilder,
        string connectionString,
        params IEnumerable<Assembly> assemblies)
    {
        return hostBuilder.ConfigureServices((context, services) =>
        {
            services.AddHeroMessagingProduction(connectionString, assemblies);
        });
    }
}
