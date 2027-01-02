using System.Reflection;
using System.Threading.Tasks.Sources;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.ErrorHandling;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Policies;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Abstractions.Sagas;
using HeroMessaging.Abstractions.Scheduling;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Choreography;
using HeroMessaging.ErrorHandling;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Idempotency.Storage;
using HeroMessaging.Orchestration;
using HeroMessaging.Policies;
using HeroMessaging.Processing;
using HeroMessaging.Processing.Decorators;
using HeroMessaging.Resilience;
using HeroMessaging.Scheduling;
using HeroMessaging.Storage;
using HeroMessaging.Transport.InMemory;
using HeroMessaging.Utilities;
using HeroMessaging.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class ZeroAllocationHotPathTests
{
    private const int WarmupIterations = 100;
    private const int MeasuredIterations = 1000;

    [Fact]
    public async Task CommandProcessor_SendAsync_ZeroAllocationsOnSyncSuccess()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingCommand>, PingCommandHandler>()
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);
        var command = new PingCommand();

        for (var i = 0; i < WarmupIterations; i++)
        {
            await processor.SendAsync(command, CancellationToken.None);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendAsync(command, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(WarmupIterations + MeasuredIterations, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task CommandProcessor_SendAsyncWithResponse_ZeroAllocationsOnSyncSuccess()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingResponseCommand, string>, PingResponseCommandHandler>()
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);
        var command = new PingResponseCommand();

        for (var i = 0; i < WarmupIterations; i++)
        {
            _ = await processor.SendAsync(command, CancellationToken.None);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendAsync(command, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(WarmupIterations + MeasuredIterations, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task QueryProcessor_SendAsync_ZeroAllocationsOnSyncSuccess()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<PingQuery, string>, PingQueryHandler>()
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);
        var query = new PingQuery();

        for (var i = 0; i < WarmupIterations; i++)
        {
            _ = await processor.SendAsync(query, CancellationToken.None);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.SendAsync(query, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(WarmupIterations + MeasuredIterations, processor.GetMetrics().ProcessedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandProcessor_FaultedAndSyncThrow_PreserveIdentityAndReleaseLock(bool returnsFaultedTask)
    {
        var failure = new InvalidOperationException("command failure");
        var calls = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingCommand>>(new DelegateCommandHandler(_ =>
            {
                if (++calls > 1) return Task.CompletedTask;
                if (returnsFaultedTask) return Task.FromException(failure);
                throw failure;
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        var task = processor.SendAsync(new PingCommand(), TestContext.Current.CancellationToken);
        var observed = await Record.ExceptionAsync(() => task);

        Assert.Same(failure, observed);
        Assert.Equal(1, processor.GetMetrics().FailedCount);
        await processor.SendAsync(new PingCommand(), TestContext.Current.CancellationToken);
        Assert.Equal(1, processor.GetMetrics().ProcessedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandProcessor_Canceled_PreservesTokenAndReleasesLock(bool returnsCanceledTask)
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingResponseCommand, string>>(new DelegateResponseCommandHandler(ct =>
            {
                if (++calls > 1) return Task.FromResult("ok");
                cts.Cancel();
                if (returnsCanceledTask) return Task.FromCanceled<string>(ct);
                ct.ThrowIfCancellationRequested();
                return Task.FromResult("unreachable");
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        var task = processor.SendAsync(new PingResponseCommand(), cts.Token);
        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        Assert.Equal(cts.Token, observed.CancellationToken);
        Assert.True(task.IsCanceled);
        Assert.Equal(0, processor.GetMetrics().FailedCount);
        Assert.Equal("ok", await processor.SendAsync(new PingResponseCommand(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CommandProcessor_ContendedLock_SerializesAndCompletesBoth()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingCommand>>(new DelegateCommandHandler(async _ =>
            {
                var current = Interlocked.Increment(ref active);
                maxActive = Math.Max(maxActive, current);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                Interlocked.Decrement(ref active);
            }))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider, processingOptions: new ProcessingOptions { SequentialProcessing = true });

        var first = processor.SendAsync(new PingCommand(), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = processor.SendAsync(new PingCommand(), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, maxActive);
        Assert.Equal(2, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task QueryProcessor_ContendedLock_SerializesAndCompletesBoth()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var provider = new ServiceCollection()
            .AddSingleton<IQueryHandler<PingQuery, string>>(new DelegateQueryHandler(async _ =>
            {
                var call = Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return call.ToString();
            }))
            .BuildServiceProvider();
        await using var processor = new QueryProcessor(provider);

        var first = processor.SendAsync(new PingQuery(), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = processor.SendAsync(new PingQuery(), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);

        release.SetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(["1", "2"], results);
        Assert.Equal(2, processor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task Processors_PreCanceledAndMissingAndDisposed_ReturnFaultedOrCanceledTasks()
    {
        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        var ctorError = new InvalidOperationException("ctor boom");

        using var throwingProvider = new ServiceCollection()
            .AddTransient<ICommandHandler<PingCommand>>(_ => throw ctorError)
            .AddTransient<IQueryHandler<PingQuery, string>>(_ => throw ctorError)
            .BuildServiceProvider();
        await using (var commandProcessor = new CommandProcessor(throwingProvider))
        await using (var queryProcessor = new QueryProcessor(throwingProvider))
        {
            var cmdTask = commandProcessor.SendAsync(new PingCommand(), preCanceled.Token);
            var qryTask = queryProcessor.SendAsync(new PingQuery(), preCanceled.Token);
            Assert.Same(ctorError, await Record.ExceptionAsync(() => cmdTask));
            Assert.Same(ctorError, await Record.ExceptionAsync(() => qryTask));
        }

        using var emptyProvider = new ServiceCollection().BuildServiceProvider();
        var cmdMissing = new CommandProcessor(emptyProvider);
        var qryMissing = new QueryProcessor(emptyProvider);
        await using (cmdMissing)
        await using (qryMissing)
        {
            Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => cmdMissing.SendAsync(new PingCommand(), TestContext.Current.CancellationToken)));
            Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => qryMissing.SendAsync(new PingQuery(), TestContext.Current.CancellationToken)));
            Assert.IsType<ArgumentNullException>(await Record.ExceptionAsync(() => cmdMissing.SendAsync(null!, TestContext.Current.CancellationToken)));
            Assert.IsType<ArgumentNullException>(await Record.ExceptionAsync(() => qryMissing.SendAsync<string>(null!, TestContext.Current.CancellationToken)));
        }

        Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => cmdMissing.SendAsync(new PingCommand(), TestContext.Current.CancellationToken)));
        Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => qryMissing.SendAsync(new PingQuery(), TestContext.Current.CancellationToken)));

        var invoked = false;
        using var cancelProvider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingCommand>>(new DelegateCommandHandler(_ =>
            {
                invoked = true;
                return Task.CompletedTask;
            }))
            .AddSingleton<IQueryHandler<PingQuery, string>>(new DelegateQueryHandler(_ =>
            {
                invoked = true;
                return Task.FromResult("no");
            }))
            .BuildServiceProvider();
        await using var cmdProc = new CommandProcessor(cancelProvider);
        await using var qryProc = new QueryProcessor(cancelProvider);
        var cmdCanceled = cmdProc.SendAsync(new PingCommand(), preCanceled.Token);
        var qryCanceled = qryProc.SendAsync(new PingQuery(), preCanceled.Token);
        Assert.True(cmdCanceled.IsCanceled);
        Assert.True(qryCanceled.IsCanceled);
        Assert.Equal(preCanceled.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmdCanceled)).CancellationToken);
        Assert.Equal(preCanceled.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => qryCanceled)).CancellationToken);
        Assert.False(invoked);
    }

    [Fact]
    public async Task CommandProcessor_HandlerOwnedTargetInvocationException_IsPreserved()
    {
        var inner = new InvalidOperationException("inner");
        var wrapper = new TargetInvocationException("wrapper", inner);
        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingResponseCommand, string>>(new DelegateResponseCommandHandler(_ => throw wrapper))
            .BuildServiceProvider();
        await using var processor = new CommandProcessor(provider);

        var observed = await Assert.ThrowsAsync<TargetInvocationException>(() =>
            processor.SendAsync(new PingResponseCommand(), TestContext.Current.CancellationToken));

        Assert.Same(wrapper, observed);
        Assert.Same(inner, observed.InnerException);
        Assert.Equal(1, processor.GetMetrics().FailedCount);
    }

    [Fact]
    public async Task Processors_NullTaskFromHandler_FaultsAndReleasesLock()
    {
        var ct = TestContext.Current.CancellationToken;
        var cmdCalls = 0;
        var cmdRespCalls = 0;
        var qryCalls = 0;

        using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PingCommand>>(new DelegateCommandHandler(_ =>
                ++cmdCalls == 1 ? null! : Task.CompletedTask))
            .AddSingleton<ICommandHandler<PingResponseCommand, string>>(new DelegateResponseCommandHandler(_ =>
                ++cmdRespCalls == 1 ? null! : Task.FromResult("recovered")))
            .AddSingleton<IQueryHandler<PingQuery, string>>(new DelegateQueryHandler(_ =>
                ++qryCalls == 1 ? null! : Task.FromResult("recovered")))
            .BuildServiceProvider();

        await using var cmdProcessor = new CommandProcessor(provider);
        await using var cmdRespProcessor = new CommandProcessor(provider);
        await using var qryProcessor = new QueryProcessor(provider);

        var cmdTask = cmdProcessor.SendAsync(new PingCommand(), ct);
        await Assert.ThrowsAsync<NullReferenceException>(() => cmdTask);
        Assert.Equal(1, cmdProcessor.GetMetrics().FailedCount);
        await cmdProcessor.SendAsync(new PingCommand(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, cmdProcessor.GetMetrics().ProcessedCount);

        var cmdRespTask = cmdRespProcessor.SendAsync(new PingResponseCommand(), ct);
        await Assert.ThrowsAsync<NullReferenceException>(() => cmdRespTask);
        Assert.Equal(1, cmdRespProcessor.GetMetrics().FailedCount);
        var cmdRespResult = await cmdRespProcessor.SendAsync(new PingResponseCommand(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("recovered", cmdRespResult);
        Assert.Equal(1, cmdRespProcessor.GetMetrics().ProcessedCount);

        var qryTask = qryProcessor.SendAsync(new PingQuery(), ct);
        await Assert.ThrowsAsync<NullReferenceException>(() => qryTask);
        Assert.Equal(1, qryProcessor.GetMetrics().FailedCount);
        var qryResult = await qryProcessor.SendAsync(new PingQuery(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("recovered", qryResult);
        Assert.Equal(1, qryProcessor.GetMetrics().ProcessedCount);
    }

    [Fact]
    public async Task HeroMessagingService_SendCommandAndQuery_ZeroAllocationsOnSyncSuccess()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ICommandHandler<PingCommand>, PingCommandHandler>()
            .AddSingleton<ICommandHandler<PingResponseCommand, string>, PingResponseCommandHandler>()
            .AddSingleton<IQueryHandler<PingQuery, string>, PingQueryHandler>()
            .BuildServiceProvider();
        await using var cmdProcessor = new CommandProcessor(provider);
        await using var qryProcessor = new QueryProcessor(provider);
        await using var eventBus = new EventBus(provider, Microsoft.Extensions.Logging.Abstractions.NullLogger<EventBus>.Instance);
        var service = new HeroMessagingService(cmdProcessor, qryProcessor, eventBus, TimeProvider.System);
        var command = new PingCommand();
        var responseCommand = new PingResponseCommand();
        var query = new PingQuery();

        for (var i = 0; i < WarmupIterations; i++)
        {
            await service.SendAsync(command, CancellationToken.None);
            _ = await service.SendAsync(responseCommand, CancellationToken.None);
            _ = await service.SendAsync(query, CancellationToken.None);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(service.SendAsync(command, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(service.SendAsync(responseCommand, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(service.SendAsync(query, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        var metrics = service.GetMetrics();
        Assert.Equal((WarmupIterations + MeasuredIterations) * 2, metrics.CommandsSent);
        Assert.Equal(WarmupIterations + MeasuredIterations, metrics.QueriesSent);
    }

    [Fact]
    public async Task EventBus_CachedPipelineAndSyncPublish_DispatchesAllEventsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new CountingEventHandler(WarmupIterations);
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<PingEvent>>(counter)
            .BuildServiceProvider();
        await using var eventBus = new EventBus(
            provider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EventBus>.Instance,
            new EventBusOptions { BoundedCapacity = 4096 });
        var @event = new PingEvent();

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(eventBus.PublishAsync(@event, CancellationToken.None).IsCompletedSuccessfully);
        }

        await counter.Completed.WaitAsync(TimeSpan.FromSeconds(5), ct);
        counter.Reset(MeasuredIterations);
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(eventBus.PublishAsync(@event, CancellationToken.None).IsCompletedSuccessfully);
        }

        await counter.Completed.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(WarmupIterations + MeasuredIterations, eventBus.GetMetrics().PublishedCount);
        Assert.Equal(0, eventBus.GetMetrics().FailedCount);
    }

    [Fact]
    public void ProcessingContext_WithCorrelationAndTypedLookup_AllocatesZeroBytes()
    {
        var messageId = Guid.NewGuid();
        var baseContext = new ProcessingContext("EventBus");
        string? corr = null;
        string? caus = null;

        for (var i = 0; i < WarmupIterations; i++)
        {
            var ctx = baseContext.WithCorrelation(messageId, "corr-1", "caus-1");
            corr = ctx.GetMetadataReference<string>("CorrelationId");
            caus = ctx.GetMetadataReference<string>("CausationId");
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var ctx = baseContext.WithCorrelation(messageId, "corr-1", "caus-1");
            corr = ctx.GetMetadataReference<string>("CorrelationId");
            caus = ctx.GetMetadataReference<string>("CausationId");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal("corr-1", corr);
        Assert.Equal("caus-1", caus);
    }

    [Fact]
    public void CorrelationContextDecorator_SteadyStateSyncExecution_AllocatesMinimalBytes()
    {
        var inner = new CoreMessageProcessor((_, _, _) => ValueTask.CompletedTask);
        var decorator = new CorrelationContextDecorator(inner, NullLogger<CorrelationContextDecorator>.Instance);
        var message = new PingEvent();
        var context = new ProcessingContext("EventBus");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(decorator.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(decorator.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocatedPerDelivery = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)MeasuredIterations;

        // 128 B/delivery standalone in InProcessAllocationBenchmark (down from 616 B); xUnit carries extra AsyncLocal entries
        // so ExecutionContext copy-on-write on set + restore costs ~216 B/delivery inside the test host.
        Assert.True(allocatedPerDelivery <= 256.0, $"Expected <= 256 B/delivery, actual {allocatedPerDelivery:F2} B/delivery.");
    }

    [Fact]
    public async Task EventBus_SyncPublishProducerPath_AllocatesMinimalBytesInSteadyState()
    {
        var ct = TestContext.Current.CancellationToken;
        var counter = new CountingEventHandler(MeasuredIterations);
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<PingEvent>>(counter)
            .BuildServiceProvider();
        await using var eventBus = new EventBus(
            provider,
            NullLogger<EventBus>.Instance,
            new EventBusOptions { BoundedCapacity = 4096, MaxDegreeOfParallelism = 1, MaxPooledEnvelopes = 2048 });
        var @event = new PingEvent();

        // Warm pool and worker across two passes before measuring steady-state producer allocations.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < MeasuredIterations; i++)
            {
                Assert.True(eventBus.PublishAsync(@event, CancellationToken.None).IsCompletedSuccessfully);
            }

            await counter.Completed.WaitAsync(TimeSpan.FromSeconds(5), ct);
            counter.Reset(MeasuredIterations);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(eventBus.PublishAsync(@event, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocatedPerEvent = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)MeasuredIterations;

        await counter.Completed.WaitAsync(TimeSpan.FromSeconds(5), ct);
        // MS.DI GetService(IEnumerable<T>) allocates a 32 B array per call plus amortized Channel segment chunks.
        Assert.True(allocatedPerEvent <= 64.0, $"Expected <= 64 B/event on producer path, actual {allocatedPerEvent:F2} B/event.");
    }

    [Fact]
    public void MetricsDecorator_AndInMemoryMetricsCollector_ZeroAllocationsOnSyncSuccess()
    {
        var collector = new InMemoryMetricsCollector();
        var processor = new MetricsDecorator(new SyncSuccessProcessor(), collector, TimeProvider.System);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        var snapshot = collector.GetSnapshot();
        Assert.Equal((long)(WarmupIterations + MeasuredIterations), snapshot[$"messages.{nameof(PingEvent)}.succeeded"]);
    }

    [Fact]
    public void ErrorHandlingDecorator_ZeroAllocationsOnSyncSuccess()
    {
        var processor = new ErrorHandlingDecorator(new SyncSuccessProcessor(), new NoOpErrorHandler(), NullLogger<ErrorHandlingDecorator>.Instance, TimeProvider.System);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ValidationDecorator_AndCompositeValidator_ZeroAllocationsOnSyncValid()
    {
        var validator = new CompositeValidator(new AlwaysValidValidator(), new AlwaysValidValidator());
        var processor = new ValidationDecorator(new SyncSuccessProcessor(), validator, NullLogger<ValidationDecorator>.Instance);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void RateLimitingDecorator_ZeroAllocationsOnSyncAllowed()
    {
        var processor = new RateLimitingDecorator(new SyncSuccessProcessor(), new AlwaysAllowRateLimiter(), NullLogger<RateLimitingDecorator>.Instance);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void CircuitBreakerDecorator_ZeroAllocationsOnSyncClosedSuccess()
    {
        var processor = new CircuitBreakerDecorator(new SyncSuccessProcessor(), NullLogger<CircuitBreakerDecorator>.Instance, TimeProvider.System);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void IdempotencyDecorator_WithCorrelationOverlay_DoesNotMaterializeMetadata()
    {
        var store = new SyncNullIdempotencyStore();
        var policy = new FixedKeyIdempotencyPolicy("fixed-key");
        var processor = new IdempotencyDecorator(new SyncSuccessProcessor(), store, policy, NullLogger<IdempotencyDecorator>.Instance, TimeProvider.System);
        var message = new PingEvent();
        var context = new ProcessingContext("Test").WithCorrelation(message.MessageId, "corr-1", "cause-1");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(processor.ProcessAsync(message, context, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var task = processor.ProcessAsync(message, context, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task EventBus_PublishAndWaitAsync_SingleHandlerReusesImmutableSuccessReceiptList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<PingEvent>>(new CountingEventHandler(10))
            .BuildServiceProvider();
        await using var eventBus = new EventBus(provider, NullLogger<EventBus>.Instance);
        var @event = new PingEvent();

        var first = await eventBus.PublishAndWaitAsync(@event, ct);
        var second = await eventBus.PublishAndWaitAsync(@event, ct);

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.Same(first.Handlers, second.Handlers);
        Assert.Same(first.Handlers[0], second.Handlers[0]);
    }

    [Fact]
    public async Task Decorators_DoNotDoubleConsumePooledValueTaskSourceOnSyncSuccess()
    {
        var ct = TestContext.Current.CancellationToken;
        var message = new PingEvent();
        var context = new ProcessingContext("Test");
        var pooledInner = new SingleUseValueTaskProcessor();

        var metrics = new MetricsDecorator(pooledInner, new InMemoryMetricsCollector(), TimeProvider.System);
        var breaker = new CircuitBreakerDecorator(pooledInner, NullLogger<CircuitBreakerDecorator>.Instance, TimeProvider.System);
        var errors = new ErrorHandlingDecorator(pooledInner, new NoOpErrorHandler(), NullLogger<ErrorHandlingDecorator>.Instance, TimeProvider.System);

        Assert.True((await metrics.ProcessAsync(message, context, ct)).Success);
        Assert.Equal(1, pooledInner.GetResultCalls);
        Assert.True((await breaker.ProcessAsync(message, context, ct)).Success);
        Assert.Equal(2, pooledInner.GetResultCalls);
        Assert.True((await errors.ProcessAsync(message, context, ct)).Success);
        Assert.Equal(3, pooledInner.GetResultCalls);

        var pooledStore = new SingleUseStore();
        var idempotency = new IdempotencyDecorator(
            new SyncSuccessProcessor(),
            pooledStore,
            new FixedKeyIdempotencyPolicy("pooled-key"),
            NullLogger<IdempotencyDecorator>.Instance,
            TimeProvider.System);
        Assert.True((await idempotency.ProcessAsync(message, context, ct)).Success);
        Assert.Equal(1, pooledStore.StoreSuccessGetResultCalls);
    }

    [Fact]
    public async Task InMemoryStorages_EmptyScansAllocateZeroBytes_AndQueueDequeueRespectsPriorityAndFifo()
    {
        var ct = TestContext.Current.CancellationToken;
        var outbox = new InMemoryOutboxStorage(TimeProvider.System);
        var inbox = new InMemoryInboxStorage(TimeProvider.System);
        var queue = new InMemoryQueueStorage(TimeProvider.System);
        await queue.CreateQueueAsync("orders", cancellationToken: ct);
        var outboxQuery = new OutboxQuery { Limit = 10 };
        var inboxQuery = new InboxQuery { Limit = 10 };

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(outbox.GetPendingAsync(outboxQuery, ct).IsCompletedSuccessfully);
            Assert.True(inbox.GetPendingAsync(inboxQuery, ct).IsCompletedSuccessfully);
            Assert.True(queue.DequeueAsync("orders", ct).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(outbox.GetPendingAsync(outboxQuery, ct).IsCompletedSuccessfully);
            Assert.True(inbox.GetPendingAsync(inboxQuery, ct).IsCompletedSuccessfully);
            Assert.True(queue.DequeueAsync("orders", ct).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        var low = new PingEvent();
        var highFirst = new PingEvent();
        var highSecond = new PingEvent();
        await queue.EnqueueAsync("orders", low, new EnqueueOptions { Priority = 1 }, ct);
        await queue.EnqueueAsync("orders", highFirst, new EnqueueOptions { Priority = 10 }, ct);
        await Task.Delay(15, ct);
        await queue.EnqueueAsync("orders", highSecond, new EnqueueOptions { Priority = 10 }, ct);

        Assert.Equal(highFirst.MessageId, (await queue.DequeueAsync("orders", ct))!.Message.MessageId);
        Assert.Equal(highSecond.MessageId, (await queue.DequeueAsync("orders", ct))!.Message.MessageId);
        Assert.Equal(low.MessageId, (await queue.DequeueAsync("orders", ct))!.Message.MessageId);
    }

    [Fact]
    public async Task RequiredFieldsValidator_ValidMessage_AllocatesZeroBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var validator = new RequiredFieldsValidator();
        var valid = new ValidPingMessage();
        var invalid = new RequiredPropertyMessage();

        var invalidVt = validator.ValidateAsync(invalid, ct);
        Assert.True(invalidVt.IsCompletedSuccessfully);
        Assert.False((await invalidVt).IsValid);
        for (var i = 0; i < WarmupIterations; i++)
        {
            var warmupVt = validator.ValidateAsync(valid, ct);
            Assert.True(warmupVt.IsCompletedSuccessfully);
            Assert.True((await warmupVt).IsValid);
        }

        ValueTask<ValidationResult> last = default;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            last = validator.ValidateAsync(valid, ct);
            Assert.True(last.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True((await last).IsValid);
    }

    [Fact]
    public async Task BatchDecorator_Disabled_AllocatesZeroBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var decorator = await BatchDecorator.CreateAsync(
            new SyncSuccessProcessor(),
            new BatchProcessingOptions { Enabled = false },
            NullLogger<BatchDecorator>.Instance,
            TimeProvider.System,
            ct);
        var message = new PingEvent();
        var context = new ProcessingContext("Test");

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(decorator.ProcessAsync(message, context, ct).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            var vt = decorator.ProcessAsync(message, context, ct);
            Assert.True(vt.IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void InMemoryRemainingStores_EmptyScansAndCleanup_AllocateZeroBytes()
    {
        var idempotencyStore = new InMemoryIdempotencyStore(TimeProvider.System);
        var scheduledStorage = new InMemoryScheduledMessageStorage(TimeProvider.System);
        var sagaRepo = new InMemorySagaRepository<TestSaga>(TimeProvider.System);
        var dlq = new InMemoryDeadLetterQueue(NullLogger<InMemoryDeadLetterQueue>.Instance, TimeProvider.System);
        var asOf = DateTimeOffset.UtcNow;

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(idempotencyStore.CleanupExpiredAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.GetDueAsync(asOf, 10, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.GetPendingCountAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.CleanupAsync(asOf, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(sagaRepo.FindByStateAsync("Running", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(sagaRepo.FindStaleAsync(TimeSpan.FromMinutes(1), CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(dlq.GetDeadLetterCountAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(dlq.GetDeadLettersAsync<PingEvent>(10, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(idempotencyStore.CleanupExpiredAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.GetDueAsync(asOf, 10, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.GetPendingCountAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(scheduledStorage.CleanupAsync(asOf, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(sagaRepo.FindByStateAsync("Running", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(sagaRepo.FindStaleAsync(TimeSpan.FromMinutes(1), CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(dlq.GetDeadLetterCountAsync(CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(dlq.GetDeadLettersAsync<PingEvent>(10, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task InMemoryTransport_SyncSendAndTopicPublish_DrainCleanlyOnStop()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var transport = new InMemoryTransport(new InMemoryTransportOptions(), TimeProvider.System);
        await transport.ConnectAsync(ct);

        var queue = TransportAddress.Queue("wave9-queue");
        var topic = TransportAddress.Topic("wave9-topic");
        var queueCount = 0;
        var topicCount = 0;
        var queueDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var topicDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var qConsumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            if (Interlocked.Increment(ref queueCount) == 5) queueDone.TrySetResult();
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, ct);

        var tConsumer = await transport.SubscribeAsync(topic, (_, _, _) =>
        {
            if (Interlocked.Increment(ref topicCount) == 5) topicDone.TrySetResult();
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, ct);

        var envelope = new TransportEnvelope("Ping", ReadOnlyMemory<byte>.Empty);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(transport.SendAsync(queue, envelope, ct).IsCompletedSuccessfully);
            Assert.True(transport.PublishAsync(topic, envelope, ct).IsCompletedSuccessfully);
        }

        await Task.WhenAll(queueDone.Task, topicDone.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await qConsumer.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await tConsumer.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(5, qConsumer.GetMetrics().MessagesAcknowledged);
        Assert.Equal(5, tConsumer.GetMetrics().MessagesAcknowledged);
    }

    [Fact]
    public async Task InMemoryScheduler_CompletedDeliveries_DoNotLeakBackgroundTasks()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var handler = new SignalDeliveryHandler();
        using var scheduler = new InMemoryScheduler(handler, timeProvider);

        var result = await scheduler.ScheduleAsync(new PingEvent(), TimeSpan.Zero, cancellationToken: ct);
        Assert.True(result.Success);
        await handler.Delivered.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Advance the fake clock until the post-delivery 60s cleanup timer has fired and removed the entry.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (await scheduler.GetScheduledAsync(result.ScheduleId, ct) is not null && DateTime.UtcNow < deadline)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(61));
            await Task.Delay(5, ct);
        }

        Assert.Null(await scheduler.GetScheduledAsync(result.ScheduleId, ct));

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (scheduler.ActiveBackgroundTaskCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, ct);
        }

        Assert.Equal(0, scheduler.ActiveBackgroundTaskCount);
    }

    [Fact]
    public async Task EventBus_CorrelationContext_PreservesValuesAcrossAsyncYield()
    {
        var ct = TestContext.Current.CancellationToken;
        var captured = new TaskCompletionSource<(string? Corr, string? MsgId, CorrelationState? State)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IEventHandler<PingEvent>>(new DelegateEventHandler(async msg =>
            {
                await Task.Yield();
                captured.TrySetResult((CorrelationContext.CurrentCorrelationId, CorrelationContext.CurrentMessageId, CorrelationContext.Current));
            }))
            .BuildServiceProvider();
        await using var bus = new EventBus(provider, NullLogger<EventBus>.Instance);
        var message = new PingEvent();

        var receipt = await bus.PublishAndWaitAsync(message, ct);
        Assert.True(receipt.Success);
        var (corr, msgId, state) = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var expected = message.MessageId.ToString();
        Assert.Equal(expected, msgId);
        Assert.Equal(expected, corr);
        Assert.NotNull(state);
        Assert.Equal(expected, state.MessageId);
        Assert.Equal(expected, state.CorrelationId);
    }

    [Fact]
    public async Task TokenBucketRateLimiter_ConcurrentDispose_LeavesZeroScopedBuckets()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var round = 0; round < 50; round++)
        {
            var limiter = new TokenBucketRateLimiter(new TokenBucketOptions
            {
                Capacity = 10,
                RefillRate = 1.0,
                Behavior = RateLimitBehavior.Reject,
                EnableScoping = true,
                MaxScopedKeys = 64
            }, TimeProvider.System);

            using var start = new ManualResetEventSlim(false);
            var tasks = new Task[4];
            for (var t = 0; t < tasks.Length; t++)
            {
                var workerId = t;
                tasks[t] = Task.Run(async () =>
                {
                    start.Wait(ct);
                    for (var i = 0; i < 100; i++)
                    {
                        try
                        {
                            await limiter.AcquireAsync($"scope-{workerId}-{i}", 1, ct).ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }
                }, ct);
            }

            start.Set();
            await Task.Yield();
            limiter.Dispose();
            await Task.WhenAll(tasks);

            Assert.Equal(0, limiter.ScopedBucketCount);
        }
    }

    [Fact]
    public void TokenBucketRateLimiter_SyncAcquireAndReject_AllocatesZeroBytes_AndEnforcesMaxScopedKeys()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var limiter = new TokenBucketRateLimiter(new TokenBucketOptions
        {
            Capacity = 10_000,
            RefillRate = 1.0,
            Behavior = RateLimitBehavior.Reject,
            EnableScoping = true,
            MaxScopedKeys = 3
        }, timeProvider);

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(limiter.AcquireAsync(null, 1, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(limiter.AcquireAsync(null, 1, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        using var rejectLimiter = new TokenBucketRateLimiter(new TokenBucketOptions
        {
            Capacity = 1,
            RefillRate = 0.001,
            Behavior = RateLimitBehavior.Reject
        }, timeProvider);
        Assert.True(rejectLimiter.AcquireAsync(null, 1, CancellationToken.None).IsCompletedSuccessfully);
        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(rejectLimiter.AcquireAsync(null, 1, CancellationToken.None).IsCompletedSuccessfully);
        }

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(rejectLimiter.AcquireAsync(null, 1, CancellationToken.None).IsCompletedSuccessfully);
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        for (var i = 0; i < 5; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            Assert.True(limiter.AcquireAsync($"tenant-{i}", 1, CancellationToken.None).IsCompletedSuccessfully);
        }

        Assert.Equal(3, limiter.ScopedBucketCount);
    }

    [Fact]
    public void ConnectionHealthMetrics_RecordSuccessAndAverage_AllocatesZeroBytes_AndBoundsMemory()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var monitor = new ConnectionHealthMonitor(NullLogger<ConnectionHealthMonitor>.Instance, timeProvider);
        var metrics = monitor.GetMetrics("db");
        var duration = TimeSpan.FromMilliseconds(10);

        for (var i = 0; i < WarmupIterations; i++)
        {
            metrics.RecordSuccess(duration);
            _ = metrics.AverageResponseTime;
            _ = monitor.GetOverallHealth();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            metrics.RecordSuccess(duration);
            _ = metrics.AverageResponseTime;
            _ = monitor.GetOverallHealth();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        var totalToRecord = ConnectionHealthMetrics.MaxRecentSamples + 500;
        var bounded = new ConnectionHealthMetrics(timeProvider);
        for (var i = 0; i < totalToRecord; i++)
        {
            bounded.RecordSuccess(TimeSpan.FromMilliseconds(20));
        }

        Assert.Equal(ConnectionHealthMetrics.MaxRecentSamples, bounded.RecentSampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(20), bounded.AverageResponseTime);
        Assert.Equal(totalToRecord, bounded.TotalRequests);
    }

    [Fact]
    public void DefaultJsonSerializer_LargeStringDeserialize_AndWriterReuse_WorkAccurately()
    {
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var payload = new LargeJsonPayload { Text = new string('a', 2048) };
        var json = serializer.SerializeToString(payload);
        var expectedBytes = serializer.GetJsonByteCount(payload);

        var decoded = serializer.DeserializeFromString<LargeJsonPayload>(json);
        Assert.NotNull(decoded);
        Assert.Equal(payload.Text, decoded.Text);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(json), expectedBytes);
    }

    private sealed class LargeJsonPayload
    {
        public string Text { get; set; } = string.Empty;
    }

    private sealed class ValidPingMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class RequiredPropertyMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;

        [Required]
        public string? Name { get; set; }
    }

    private sealed class TestSaga : ISaga
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
        public string CurrentState { get; set; } = "Initial";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public bool IsCompleted { get; set; }
        public int Version { get; set; }
    }

    private sealed class SignalDeliveryHandler : IMessageDeliveryHandler
    {
        private readonly TaskCompletionSource _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Delivered => _delivered.Task;

        public Task DeliverAsync(ScheduledMessage scheduledMessage, CancellationToken cancellationToken = default)
        {
            _delivered.TrySetResult();
            return Task.CompletedTask;
        }

        public Task HandleDeliveryFailureAsync(Guid scheduleId, Exception exception, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class DelegateEventHandler(Func<PingEvent, Task> execute) : IEventHandler<PingEvent>
    {
        public Task HandleAsync(PingEvent message, CancellationToken cancellationToken = default) => execute(message);
    }

    private sealed class SingleUseValueTaskProcessor : IMessageProcessor, IValueTaskSource<ProcessingResult>
    {
        private short _version;
        private bool _consumed;
        public int GetResultCalls { get; private set; }

        public ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
        {
            _version++;
            _consumed = false;
            return new ValueTask<ProcessingResult>(this, _version);
        }

        public ProcessingResult GetResult(short token)
        {
            if (_consumed || token != _version) throw new InvalidOperationException("IValueTaskSource double-consumed!");
            _consumed = true;
            GetResultCalls++;
            return ProcessingResult.Successful();
        }

        public ValueTaskSourceStatus GetStatus(short token) => token == _version ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => continuation(state);
    }

    private sealed class SingleUseStore : IIdempotencyStore, IValueTaskSource
    {
        private short _version;
        private bool _consumed;
        public int StoreSuccessGetResultCalls { get; private set; }

        public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default) => default;
        public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            _version++;
            _consumed = false;
            return new ValueTask(this, _version);
        }
        public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl, CancellationToken cancellationToken = default) => default;
        public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default) => new(false);
        public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) => new(0);

        public void GetResult(short token)
        {
            if (_consumed || token != _version) throw new InvalidOperationException("IValueTaskSource double-consumed!");
            _consumed = true;
            StoreSuccessGetResultCalls++;
        }

        public ValueTaskSourceStatus GetStatus(short token) => token == _version ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => continuation(state);
    }

    private sealed class SyncSuccessProcessor : IMessageProcessor
    {
        private static readonly ValueTask<ProcessingResult> Ok = new(ProcessingResult.Successful());
        public ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default) => Ok;
    }

    private sealed class NoOpErrorHandler : IErrorHandler
    {
        public Task<ErrorHandlingResult> HandleErrorAsync<T>(T message, Exception error, ErrorContext context, CancellationToken cancellationToken = default) where T : IMessage
            => Task.FromResult(ErrorHandlingResult.Discard("unused"));
    }

    private sealed class AlwaysValidValidator : IMessageValidator
    {
        private static readonly ValueTask<ValidationResult> Valid = new(ValidationResult.Success());
        public ValueTask<ValidationResult> ValidateAsync(IMessage message, CancellationToken cancellationToken = default) => Valid;
    }

    private sealed class AlwaysAllowRateLimiter : IRateLimiter
    {
        private static readonly ValueTask<RateLimitResult> Allowed = new(RateLimitResult.Success(remainingPermits: 100));
        public ValueTask<RateLimitResult> AcquireAsync(string? key = null, int permits = 1, CancellationToken cancellationToken = default) => Allowed;
        public RateLimiterStatistics GetStatistics(string? key = null) => new();
    }

    private sealed class SyncNullIdempotencyStore : IIdempotencyStore
    {
        public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default) => default;
        public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl, CancellationToken cancellationToken = default) => default;
        public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl, CancellationToken cancellationToken = default) => default;
        public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default) => new(false);
        public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) => new(0);
    }

    private sealed class FixedKeyIdempotencyPolicy(string key) : IIdempotencyPolicy
    {
        public IIdempotencyKeyGenerator KeyGenerator { get; } = new FixedKeyGenerator(key);
        public TimeSpan SuccessTtl => TimeSpan.FromMinutes(1);
        public TimeSpan FailureTtl => TimeSpan.FromMinutes(1);
        public bool CacheFailures => false;
        public bool IsIdempotentFailure(Exception exception) => false;

        private sealed class FixedKeyGenerator(string key) : IIdempotencyKeyGenerator
        {
            public string GenerateKey(IMessage message, ProcessingContext context) => key;
        }
    }

    private sealed class PingEvent : IEvent
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class CountingEventHandler(int target) : IEventHandler<PingEvent>
    {
        private int _target = target;
        private int _count;
        private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completed => _tcs.Task;

        public void Reset(int target)
        {
            _target = target;
            Volatile.Write(ref _count, 0);
            _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task HandleAsync(PingEvent message, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _count) == _target)
            {
                _tcs.TrySetResult();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class PingCommand : ICommand
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class PingResponseCommand : ICommand<string>
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class PingQuery : IQuery<string>
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class PingCommandHandler : ICommandHandler<PingCommand>
    {
        public Task HandleAsync(PingCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PingResponseCommandHandler : ICommandHandler<PingResponseCommand, string>
    {
        private static readonly Task<string> CachedResult = Task.FromResult("ok");
        public Task<string> HandleAsync(PingResponseCommand command, CancellationToken cancellationToken = default) => CachedResult;
    }

    private sealed class PingQueryHandler : IQueryHandler<PingQuery, string>
    {
        private static readonly Task<string> CachedResult = Task.FromResult("ok");
        public Task<string> HandleAsync(PingQuery query, CancellationToken cancellationToken = default) => CachedResult;
    }

    private sealed class DelegateCommandHandler(Func<CancellationToken, Task> execute) : ICommandHandler<PingCommand>
    {
        public Task HandleAsync(PingCommand command, CancellationToken cancellationToken = default) => execute(cancellationToken);
    }

    private sealed class DelegateResponseCommandHandler(Func<CancellationToken, Task<string>> execute) : ICommandHandler<PingResponseCommand, string>
    {
        public Task<string> HandleAsync(PingResponseCommand command, CancellationToken cancellationToken = default) => execute(cancellationToken);
    }

    private sealed class DelegateQueryHandler(Func<CancellationToken, Task<string>> execute) : IQueryHandler<PingQuery, string>
    {
        public Task<string> HandleAsync(PingQuery query, CancellationToken cancellationToken = default) => execute(cancellationToken);
    }
}
