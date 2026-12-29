using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering JSON serialization
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIServiceCollectionForJsonSerialization
{
    /// <summary>
    /// Add JSON serialization support to HeroMessaging
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("JSON serialization and deserialization might require types that cannot be statically analyzed. Use the overload accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
    [RequiresDynamicCode("JSON serialization and deserialization might require types that cannot be statically analyzed and might need runtime code generation. Use the overload accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
#endif
    public static IServiceCollection AddHeroMessagingJsonSerializer(
        this IServiceCollection services,
        SerializationOptions? options = null,
        JsonSerializerOptions? jsonOptions = null)
    {
        services.TryAddSingleton<IMessageSerializer>(sp =>
            new JsonMessageSerializer(options, jsonOptions));

        return services;
    }

    /// <summary>
    /// Add JSON serialization support with custom configuration
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("JSON serialization and deserialization might require types that cannot be statically analyzed. Use the overload accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
    [RequiresDynamicCode("JSON serialization and deserialization might require types that cannot be statically analyzed and might need runtime code generation. Use the overload accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
#endif
    public static IServiceCollection AddHeroMessagingJsonSerializer(
        this IServiceCollection services,
        Action<SerializationOptions> configureOptions,
        Action<JsonSerializerOptions>? configureJsonOptions = null)
    {
        var options = new SerializationOptions();
        configureOptions(options);

        JsonSerializerOptions? jsonOptions = null;
        if (configureJsonOptions != null)
        {
            jsonOptions = new JsonSerializerOptions();
            configureJsonOptions(jsonOptions);
        }

        return services.AddHeroMessagingJsonSerializer(options, jsonOptions);
    }

    /// <summary>
    /// Add NativeAOT-compatible JSON serialization support using a source-generated <see cref="JsonSerializerContext"/>.
    /// </summary>
    public static IServiceCollection AddHeroMessagingJsonSerializer(
        this IServiceCollection services,
        JsonSerializerContext context,
        SerializationOptions? options = null)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        services.TryAddSingleton<IMessageSerializer>(_ =>
            new JsonMessageSerializer(context, options));

        return services;
    }

    /// <summary>
    /// Add NativeAOT-compatible JSON serialization support using an explicit <see cref="IJsonTypeInfoResolver"/>.
    /// </summary>
    public static IServiceCollection AddHeroMessagingJsonSerializer(
        this IServiceCollection services,
        IJsonTypeInfoResolver typeInfoResolver,
        SerializationOptions? options = null,
        JsonSerializerOptions? jsonOptions = null)
    {
        if (typeInfoResolver is null)
        {
            throw new ArgumentNullException(nameof(typeInfoResolver));
        }

        services.TryAddSingleton<IMessageSerializer>(_ =>
            new JsonMessageSerializer(typeInfoResolver, options, jsonOptions));

        return services;
    }
}
