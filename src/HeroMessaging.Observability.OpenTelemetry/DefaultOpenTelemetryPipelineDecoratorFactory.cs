using HeroMessaging.Abstractions.Observability;
using HeroMessaging.Abstractions.Processing;

namespace HeroMessaging.Observability.OpenTelemetry;

internal sealed class DefaultOpenTelemetryPipelineDecoratorFactory : IOpenTelemetryPipelineDecoratorFactory
{
    public IMessageProcessor Create(IMessageProcessor inner, TimeProvider timeProvider) =>
        new OpenTelemetryDecorator(inner, timeProvider);
}
