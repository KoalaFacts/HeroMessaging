#if NET6_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Builder for configuring serialization plugins
/// </summary>
public interface ISerializationBuilder
{
    /// <summary>
    /// Use custom serializer implementation
    /// </summary>
#if NET6_0_OR_GREATER
    ISerializationBuilder UseCustom<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IMessageSerializer;
#else
    ISerializationBuilder UseCustom<T>() where T : class, IMessageSerializer;
#endif

    /// <summary>
    /// Use custom serializer instance
    /// </summary>
    ISerializationBuilder UseCustom(IMessageSerializer serializer);

    /// <summary>
    /// Add serializer for specific message type
    /// </summary>
#if NET6_0_OR_GREATER
    ISerializationBuilder AddTypeSerializer<TMessage, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSerializer>()
#else
    ISerializationBuilder AddTypeSerializer<TMessage, TSerializer>()
#endif
        where TSerializer : class, IMessageSerializer;

    /// <summary>
    /// Set default serializer
    /// </summary>
#if NET6_0_OR_GREATER
    ISerializationBuilder SetDefault<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IMessageSerializer;
#else
    ISerializationBuilder SetDefault<T>() where T : class, IMessageSerializer;
#endif

    /// <summary>
    /// Enable compression for all serializers
    /// </summary>
    ISerializationBuilder WithCompression(CompressionLevel level = CompressionLevel.Optimal);

    /// <summary>
    /// Set maximum message size
    /// </summary>
    ISerializationBuilder WithMaxMessageSize(int maxSizeInBytes);

    /// <summary>
    /// Build and return the service collection
    /// </summary>
    IServiceCollection Build();
}

/// <summary>
/// Compression level for message serialization
/// </summary>
public enum CompressionLevel
{
    /// <summary>
    /// No compression
    /// </summary>
    None = 0,

    /// <summary>
    /// Fastest compression (lowest ratio)
    /// </summary>
    Fastest = 1,

    /// <summary>
    /// Balanced compression
    /// </summary>
    Optimal = 2,

    /// <summary>
    /// Maximum compression (highest ratio, slowest)
    /// </summary>
    SmallestSize = 3,

    /// <summary>
    /// Alias for SmallestSize for backward compatibility
    /// </summary>
    Maximum = SmallestSize
}
