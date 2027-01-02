using HeroMessaging.Abstractions.Metrics;
using HeroMessaging.Processing.Decorators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Pre-configured pipeline configurations for different scenarios
/// </summary>
public static class PipelineConfigurations
{
    /// <summary>
    /// Pipeline for high-throughput scenarios with minimal overhead
    /// </summary>
    public static MessageProcessingPipelineBuilder HighThroughput(IServiceProvider serviceProvider)
    {
        if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));
        return new MessageProcessingPipelineBuilder(serviceProvider)
            .UseMetrics()
            .UseRetry(new ExponentialBackoffRetryPolicy(maxRetries: 1)); // Minimal retries
    }

    /// <summary>
    /// Pipeline for critical business operations with full safety
    /// </summary>
    public static MessageProcessingPipelineBuilder CriticalBusiness(IServiceProvider serviceProvider)
    {
        if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));
        return new MessageProcessingPipelineBuilder(serviceProvider)
            .UseMetrics()
            .UseLogging(LogLevel.Information, logPayload: true)
            .UseValidation()
            .UseCircuitBreaker(new CircuitBreakerOptions
            {
                FailureThreshold = 10,
                FailureRateThreshold = 0.3,
                BreakDuration = TimeSpan.FromMinutes(1),
                MinimumThroughput = 20
            })
            .UseErrorHandling(maxRetries: 5)
            .UseRetry(new ExponentialBackoffRetryPolicy(maxRetries: 5));
    }

    /// <summary>
    /// Pipeline for development with extensive logging
    /// </summary>
    public static MessageProcessingPipelineBuilder Development(IServiceProvider serviceProvider)
    {
        if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));
        return new MessageProcessingPipelineBuilder(serviceProvider)
            .UseLogging(LogLevel.Debug, logPayload: true)
            .UseValidation()
            .UseRetry(new ExponentialBackoffRetryPolicy(maxRetries: 2));
    }

    /// <summary>
    /// Pipeline for integration scenarios with external systems
    /// </summary>
    public static MessageProcessingPipelineBuilder Integration(IServiceProvider serviceProvider)
    {
        if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));
        return new MessageProcessingPipelineBuilder(serviceProvider)
            .UseMetrics()
            .UseLogging(LogLevel.Information)
            .UseValidation()
            .UseCircuitBreaker(new CircuitBreakerOptions
            {
                FailureThreshold = 5,
                FailureRateThreshold = 0.5,
                BreakDuration = TimeSpan.FromSeconds(30),
                MinimumThroughput = 10
            })
            .UseErrorHandling(maxRetries: 3)
            .UseRetry(new ExponentialBackoffRetryPolicy(
                maxRetries: 3,
                baseDelay: TimeSpan.FromSeconds(2),
                maxDelay: TimeSpan.FromMinutes(1)));
    }

    /// <summary>
    /// Minimal pipeline with no decorators
    /// </summary>
    public static MessageProcessingPipelineBuilder Minimal(IServiceProvider serviceProvider)
    {
        if (serviceProvider == null) throw new ArgumentNullException(nameof(serviceProvider));
        return new MessageProcessingPipelineBuilder(serviceProvider);
    }
}

/// <summary>
/// Extension methods for pipeline configuration
/// </summary>
// ReSharper disable once CheckNamespace
public static class ExtensionsToIServiceCollectionForPipeline
{
    /// <summary>
    /// Executes add message processing pipeline.
    /// </summary>
    public static IServiceCollection AddMessageProcessingPipeline(this IServiceCollection services)
    {
        if (services == null) throw new ArgumentNullException(nameof(services));

        // Register pipeline builder as factory
        services.TryAddTransient(provider =>
            new MessageProcessingPipelineBuilder(provider));

        return services;
    }

    /// <summary>
    /// Registers the opt-in <see cref="InMemoryMetricsCollector"/> as the <see cref="IMetricsCollector"/> singleton.
    /// Note that registering an <see cref="IMetricsCollector"/> disables <see cref="EventBus"/> pipeline caching.
    /// </summary>
    public static IServiceCollection AddInMemoryMetrics(this IServiceCollection services)
    {
        if (services == null) throw new ArgumentNullException(nameof(services));
        services.TryAddSingleton<IMetricsCollector, InMemoryMetricsCollector>();
        return services;
    }
    /// <summary>
    /// Executes use predefined pipeline.
    /// </summary>

    public static MessageProcessingPipelineBuilder UsePredefinedPipeline(
        this MessageProcessingPipelineBuilder builder,
        PipelineProfile profile,
        IServiceProvider serviceProvider)
    {
        return profile switch
        {
            PipelineProfile.HighThroughput => PipelineConfigurations.HighThroughput(serviceProvider),
            PipelineProfile.CriticalBusiness => PipelineConfigurations.CriticalBusiness(serviceProvider),
            PipelineProfile.Development => PipelineConfigurations.Development(serviceProvider),
            PipelineProfile.Integration => PipelineConfigurations.Integration(serviceProvider),
            PipelineProfile.Minimal => PipelineConfigurations.Minimal(serviceProvider),
            _ => builder
        };
    }
}
/// <summary>
/// Defines values for pipeline profile.
/// </summary>

public enum PipelineProfile
{
    /// <summary>
    /// Specifies high throughput.
    /// </summary>
    HighThroughput,
    /// <summary>
    /// Specifies critical business.
    /// </summary>
    CriticalBusiness,
    /// <summary>
    /// Specifies development.
    /// </summary>
    Development,
    /// <summary>
    /// Specifies integration.
    /// </summary>
    Integration,
    /// <summary>
    /// Specifies minimal.
    /// </summary>
    Minimal
}
