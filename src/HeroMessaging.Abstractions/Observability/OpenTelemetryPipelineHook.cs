using HeroMessaging.Abstractions.Processing;

namespace HeroMessaging.Abstractions.Observability;

/// <summary>
/// Factory for creating OpenTelemetry pipeline decorators without reflection.
/// </summary>
public interface IOpenTelemetryPipelineDecoratorFactory
{
    /// <summary>
    /// Wraps <paramref name="inner"/> with an OpenTelemetry instrumentation decorator.
    /// </summary>
    /// <param name="inner">The inner message processor to wrap.</param>
    /// <param name="timeProvider">The time provider used for duration measurement.</param>
    /// <returns>The wrapped message processor.</returns>
    IMessageProcessor Create(IMessageProcessor inner, TimeProvider timeProvider);
}

/// <summary>
/// Reflection-free registration hook allowing <c>HeroMessaging.Observability.OpenTelemetry</c>
/// to supply its pipeline decorator to <c>MessageProcessingPipelineBuilder.UseOpenTelemetry()</c>.
/// </summary>
public static class OpenTelemetryPipelineHook
{
    private static Func<IMessageProcessor, TimeProvider, IMessageProcessor>? _factory;

    /// <summary>
    /// Registers the decorator factory delegate used by <c>UseOpenTelemetry()</c> when no DI factory is registered.
    /// </summary>
    /// <param name="factory">The factory delegate that wraps an <see cref="IMessageProcessor"/>.</param>
    public static void Register(Func<IMessageProcessor, TimeProvider, IMessageProcessor> factory)
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }

        Volatile.Write(ref _factory, factory);
    }

    /// <summary>
    /// Attempts to wrap <paramref name="inner"/> using the registered OpenTelemetry decorator factory.
    /// </summary>
    /// <param name="inner">The inner message processor to wrap.</param>
    /// <param name="timeProvider">The time provider used for duration measurement.</param>
    /// <param name="wrapped">The wrapped processor when registered; otherwise <paramref name="inner"/>.</param>
    /// <returns><see langword="true"/> if a factory was registered and applied; otherwise <see langword="false"/>.</returns>
    public static bool TryWrap(IMessageProcessor inner, TimeProvider timeProvider, out IMessageProcessor wrapped)
    {
        var factory = Volatile.Read(ref _factory);
        if (factory is not null)
        {
            wrapped = factory(inner, timeProvider);
            return true;
        }

        wrapped = inner;
        return false;
    }
}
