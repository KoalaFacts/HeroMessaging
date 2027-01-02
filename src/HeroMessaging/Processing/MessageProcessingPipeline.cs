using System.Data;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Metrics;
using HeroMessaging.Abstractions.Policies;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Processing.Decorators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;

/// <summary>
/// Builder for creating message processing pipelines with decorators
/// </summary>
public class MessageProcessingPipelineBuilder(IServiceProvider serviceProvider)
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly List<Func<IMessageProcessor, IMessageProcessor>> _decorators = [];
    private HandlerScopedIdempotencyPolicy? _scopedIdempotencyPolicy;
    private CommitDeferredIdempotencyStore? _deferredIdempotencyStore;
    private TimeProvider? _timeProvider;
    private ILogger<LoggingDecorator>? _loggingLogger;
    private ILogger<CorrelationContextDecorator>? _correlationLogger;
    private ILogger<RetryDecorator>? _retryLogger;

    private TimeProvider GetTimeProvider()
    {
        var cached = Volatile.Read(ref _timeProvider);
        if (cached is not null)
        {
            return cached;
        }

        var resolved = _serviceProvider.GetRequiredService<TimeProvider>();
        return Interlocked.CompareExchange(ref _timeProvider, resolved, null) ?? resolved;
    }

    private static ILogger<T> GetOrResolveLogger<T>(ref ILogger<T>? slot, IServiceProvider serviceProvider)
    {
        var cached = Volatile.Read(ref slot);
        if (cached is not null)
        {
            return cached;
        }

        var resolved = serviceProvider.GetService<ILogger<T>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
        return Interlocked.CompareExchange(ref slot, resolved, null) ?? resolved;
    }

    /// <summary>
    /// Add logging to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseLogging(LogLevel successLevel = LogLevel.Debug, bool logPayload = false)
    {
        _decorators.Add(processor =>
        {
            var logger = GetOrResolveLogger(ref _loggingLogger, _serviceProvider);
            if (ReferenceEquals(logger, Microsoft.Extensions.Logging.Abstractions.NullLogger<LoggingDecorator>.Instance))
            {
                return processor;
            }

            return new LoggingDecorator(processor, logger, GetTimeProvider(), successLevel, logPayload);
        });
        return this;
    }

    /// <summary>
    /// Add validation to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseValidation(IMessageValidator? validator = null)
    {
        _decorators.Add(processor =>
        {
            var validatorToUse = validator ?? _serviceProvider.GetService<IMessageValidator>();
            if (validatorToUse == null)
            {
                return processor; // Skip if no validator available
            }

            var logger = _serviceProvider.GetService<ILogger<ValidationDecorator>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ValidationDecorator>.Instance;
            return new ValidationDecorator(processor, validatorToUse, logger);
        });
        return this;
    }

    /// <summary>
    /// Add idempotency (response caching) to the pipeline when an <see cref="IIdempotencyStore"/> and an
    /// <see cref="IIdempotencyPolicy"/> are registered, for example by <c>WithIdempotency()</c>; otherwise this step is skipped.
    /// </summary>
    /// <remarks>
    /// Keys are scoped to the handler (<c>{configured key}:handler:{handler type}</c>), so a redelivered message is
    /// suppressed per handler and one handler's cached response never hides another handler.
    /// Place it after validation and before error handling and retry, so only the final outcome is cached.
    /// </remarks>
    /// <returns>The builder for method chaining.</returns>
    public MessageProcessingPipelineBuilder UseIdempotency()
    {
        _decorators.Add(processor =>
        {
            var store = _serviceProvider.GetService<IIdempotencyStore>();
            var policy = _serviceProvider.GetService<IIdempotencyPolicy>();
            if (store == null || policy == null)
            {
                return processor; // Skip if idempotency is not configured
            }

            var scopedPolicy = _scopedIdempotencyPolicy;
            if (scopedPolicy == null || !ReferenceEquals(scopedPolicy.Inner, policy))
            {
                scopedPolicy = new HandlerScopedIdempotencyPolicy(policy);
                _scopedIdempotencyPolicy = scopedPolicy;
            }

            var deferredStore = _deferredIdempotencyStore;
            if (deferredStore == null || !ReferenceEquals(deferredStore.Inner, store))
            {
                deferredStore = new CommitDeferredIdempotencyStore(store);
                _deferredIdempotencyStore = deferredStore;
            }

            var logger = _serviceProvider.GetService<ILogger<IdempotencyDecorator>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyDecorator>.Instance;
            var timeProvider = _serviceProvider.GetRequiredService<TimeProvider>();
            return new IdempotencyDecorator(processor, deferredStore, scopedPolicy, logger, timeProvider);
        });
        return this;
    }

    /// <summary>
    /// Wraps handler execution in a database transaction when per-handler event transactions are configured.
    /// </summary>
    internal MessageProcessingPipelineBuilder UseEventHandlerTransaction(IsolationLevel isolationLevel)
    {
        _decorators.Add(processor =>
        {
            var transactionExecutor = _serviceProvider.GetRequiredService<ITransactionExecutor>();
            return new EventHandlerTransactionDecorator(processor, transactionExecutor, isolationLevel);
        });
        return this;
    }

    /// <summary>
    /// Add retry logic to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseRetry(IRetryPolicy? retryPolicy = null)
    {
        _decorators.Add(processor =>
        {
            var logger = GetOrResolveLogger(ref _retryLogger, _serviceProvider);
            return new RetryDecorator(processor, logger, GetTimeProvider(), retryPolicy);
        });
        return this;
    }

    /// <summary>
    /// Add error handling to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseErrorHandling(int maxRetries = 3)
    {
        _decorators.Add(processor =>
        {
            var errorHandler = _serviceProvider.GetService<IErrorHandler>();
            if (errorHandler == null)
            {
                return processor; // Skip if no error handler available
            }

            var logger = _serviceProvider.GetService<ILogger<ErrorHandlingDecorator>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ErrorHandlingDecorator>.Instance;
            var timeProvider = _serviceProvider.GetRequiredService<TimeProvider>();
            return new ErrorHandlingDecorator(processor, errorHandler, logger, timeProvider, maxRetries);
        });
        return this;
    }

    /// <summary>
    /// Add metrics collection to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseMetrics(IMetricsCollector? metricsCollector = null)
    {
        _decorators.Add(processor =>
        {
            var collector = metricsCollector ?? _serviceProvider.GetService<IMetricsCollector>();
            if (collector == null)
            {
                return processor; // Skip if no metrics collector available
            }

            var timeProvider = _serviceProvider.GetRequiredService<TimeProvider>();
            return new MetricsDecorator(processor, collector, timeProvider);
        });
        return this;
    }

    /// <summary>
    /// Add circuit breaker to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder UseCircuitBreaker(CircuitBreakerOptions? options = null)
    {
        _decorators.Add(processor =>
        {
            var logger = _serviceProvider.GetService<ILogger<CircuitBreakerDecorator>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CircuitBreakerDecorator>.Instance;
            var timeProvider = _serviceProvider.GetRequiredService<TimeProvider>();
            return new CircuitBreakerDecorator(processor, logger, timeProvider, options);
        });
        return this;
    }

    /// <summary>
    /// Add correlation context tracking to the pipeline
    /// Enables choreography pattern by automatically propagating correlation and causation IDs
    /// </summary>
    public MessageProcessingPipelineBuilder UseCorrelation()
    {
        _decorators.Add(processor =>
        {
            var logger = GetOrResolveLogger(ref _correlationLogger, _serviceProvider);
            return new CorrelationContextDecorator(processor, logger);
        });
        return this;
    }

    /// <summary>
    /// Add rate limiting to the pipeline
    /// Controls the rate at which messages are processed to protect downstream systems
    /// </summary>
    /// <param name="rateLimiter">Optional rate limiter instance. If not provided, attempts to resolve from service provider.</param>
    /// <returns>The builder for method chaining.</returns>
    public MessageProcessingPipelineBuilder UseRateLimiting(IRateLimiter? rateLimiter = null)
    {
        _decorators.Add(processor =>
        {
            var limiter = rateLimiter ?? _serviceProvider.GetService<IRateLimiter>();
            if (limiter == null)
            {
                return processor; // Skip if no rate limiter available
            }

            var logger = _serviceProvider.GetService<ILogger<RateLimitingDecorator>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RateLimitingDecorator>.Instance;
            return new RateLimitingDecorator(processor, limiter, logger);
        });
        return this;
    }

    /// <summary>
    /// Add OpenTelemetry instrumentation to the pipeline using <see cref="Abstractions.Observability.IOpenTelemetryPipelineDecoratorFactory"/>
    /// (registered by <c>AddOpenTelemetryInstrumentation()</c>) or <see cref="Abstractions.Observability.OpenTelemetryPipelineHook"/> without reflection.
    /// </summary>
    public MessageProcessingPipelineBuilder UseOpenTelemetry()
    {
        _decorators.Add(processor =>
        {
            var timeProvider = _serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
            if (_serviceProvider.GetService<Abstractions.Observability.IOpenTelemetryPipelineDecoratorFactory>() is { } factory)
            {
                return factory.Create(processor, timeProvider);
            }

            return Abstractions.Observability.OpenTelemetryPipelineHook.TryWrap(processor, timeProvider, out var wrapped)
                ? wrapped
                : processor;
        });
        return this;
    }

    /// <summary>
    /// Add a custom decorator to the pipeline
    /// </summary>
    public MessageProcessingPipelineBuilder Use(Func<IMessageProcessor, IMessageProcessor> decorator)
    {
        _decorators.Add(decorator);
        return this;
    }

    /// <summary>
    /// Build the pipeline with the configured decorators
    /// </summary>
    public IMessageProcessor Build(IMessageProcessor innerProcessor)
    {
        // Apply decorators in reverse order so they execute in the order they were added
        var pipeline = innerProcessor;
        for (int i = _decorators.Count - 1; i >= 0; i--)
        {
            pipeline = _decorators[i](pipeline);
        }
        return pipeline;
    }
}

/// <summary>
/// Core message processor that does the actual work
/// </summary>
public class CoreMessageProcessor(Func<IMessage, ProcessingContext, CancellationToken, ValueTask> processFunc) : IMessageProcessor
{
    private readonly Func<IMessage, ProcessingContext, CancellationToken, ValueTask> _processFunc = processFunc;
    /// <summary>
    /// Executes process async.
    /// </summary>


    public ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var pending = _processFunc(message, context, cancellationToken);
            if (pending.IsCompletedSuccessfully)
            {
                pending.GetAwaiter().GetResult();
                return new ValueTask<ProcessingResult>(ProcessingResult.Successful());
            }

            return CompleteAsync(pending);
        }
        catch (Exception ex)
        {
            return new ValueTask<ProcessingResult>(ProcessingResult.Failed(ex));
        }
    }

    private static async ValueTask<ProcessingResult> CompleteAsync(ValueTask pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
            return ProcessingResult.Successful();
        }
        catch (Exception ex)
        {
            return ProcessingResult.Failed(ex);
        }
    }
}
