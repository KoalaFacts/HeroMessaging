using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Extension methods for configuring transport layer options in HeroMessaging
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIHeroMessagingBuilderForTransport
{
    /// <summary>
    /// Configure in-memory queue options
    /// </summary>
    /// <param name="builder">The HeroMessaging builder</param>
    /// <param name="configure">Configuration action for queue options</param>
    /// <returns>The builder for chaining</returns>
    public static IHeroMessagingBuilder ConfigureInMemoryQueue(
        this IHeroMessagingBuilder builder,
        Action<InMemoryQueueOptions> configure)
    {
        var options = new InMemoryQueueOptions();
        configure(options);
        options.Validate();

        builder.Services.AddSingleton(options);
        return builder;
    }

    /// <summary>
    /// Use Channel-based queue mode (default, async/await based)
    /// </summary>
    /// <param name="builder">The HeroMessaging builder</param>
    /// <param name="bufferSize">Maximum queue buffer size (default: 1024)</param>
    /// <param name="dropWhenFull">Drop oldest messages when buffer is full (default: false)</param>
    /// <returns>The builder for chaining</returns>
    public static IHeroMessagingBuilder UseChannelQueue(
        this IHeroMessagingBuilder builder,
        int bufferSize = 1024,
        bool dropWhenFull = false)
    {
        return builder.ConfigureInMemoryQueue(options =>
        {
            options.Mode = QueueMode.Channel;
            options.BufferSize = bufferSize;
            options.DropWhenFull = dropWhenFull;
        });
    }
}
