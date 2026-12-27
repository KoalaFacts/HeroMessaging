#if NET6_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.Abstractions.Configuration;

/// <summary>
/// Builder for configuring storage plugins
/// </summary>
public interface IStorageBuilder
{
    /// <summary>
    /// Use in-memory storage (default)
    /// </summary>
    IStorageBuilder UseInMemory();

    /// <summary>
    /// Use in-memory storage with specific options
    /// </summary>
    IStorageBuilder UseInMemory(Action<InMemoryStorageOptions> configure);

    /// <summary>
    /// Use custom message storage implementation
    /// </summary>
#if NET6_0_OR_GREATER
    IStorageBuilder UseMessageStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IMessageStorage;
#else
    IStorageBuilder UseMessageStorage<T>() where T : class, IMessageStorage;
#endif

    /// <summary>
    /// Use custom message storage instance
    /// </summary>
    IStorageBuilder UseMessageStorage(IMessageStorage storage);

    /// <summary>
    /// Use custom outbox storage implementation
    /// </summary>
#if NET6_0_OR_GREATER
    IStorageBuilder UseOutboxStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IOutboxStorage;
#else
    IStorageBuilder UseOutboxStorage<T>() where T : class, IOutboxStorage;
#endif

    /// <summary>
    /// Use custom outbox storage instance
    /// </summary>
    IStorageBuilder UseOutboxStorage(IOutboxStorage storage);

    /// <summary>
    /// Use custom inbox storage implementation
    /// </summary>
#if NET6_0_OR_GREATER
    IStorageBuilder UseInboxStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IInboxStorage;
#else
    IStorageBuilder UseInboxStorage<T>() where T : class, IInboxStorage;
#endif

    /// <summary>
    /// Use custom inbox storage instance
    /// </summary>
    IStorageBuilder UseInboxStorage(IInboxStorage storage);

    /// <summary>
    /// Use custom queue storage implementation
    /// </summary>
#if NET6_0_OR_GREATER
    IStorageBuilder UseQueueStorage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IQueueStorage;
#else
    IStorageBuilder UseQueueStorage<T>() where T : class, IQueueStorage;
#endif

    /// <summary>
    /// Use custom queue storage instance
    /// </summary>
    IStorageBuilder UseQueueStorage(IQueueStorage storage);

    /// <summary>
    /// Enable connection pooling
    /// </summary>
    IStorageBuilder WithConnectionPooling(int maxPoolSize = 100);

    /// <summary>
    /// Enable automatic retry on transient failures
    /// </summary>
    IStorageBuilder WithRetry(int maxRetries = 3, TimeSpan? retryDelay = null);

    /// <summary>
    /// Enable circuit breaker for storage operations
    /// </summary>
    IStorageBuilder WithCircuitBreaker(int failureThreshold = 5, TimeSpan breakDuration = default);

    /// <summary>
    /// Set command timeout for storage operations
    /// </summary>
    IStorageBuilder WithCommandTimeout(TimeSpan timeout);

    /// <summary>
    /// Build and return the service collection
    /// </summary>
    IServiceCollection Build();
}

/// <summary>
/// Configuration options for in-memory storage.
/// </summary>
public class InMemoryStorageOptions
{
    /// <summary>
    /// Maximum number of messages to retain in memory. Default: 10000.
    /// </summary>
    public int MaxMessages { get; set; } = 10000;

    /// <summary>
    /// How long to retain messages before automatic cleanup. Default: 24 hours.
    /// </summary>
    public TimeSpan MessageRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether to enable storage metrics collection. Default: false.
    /// </summary>
    public bool EnableMetrics { get; set; } = false;

    /// <summary>
    /// Whether to enable message caching for faster retrieval. Default: true.
    /// </summary>
    public bool EnableCaching { get; set; } = true;
}
