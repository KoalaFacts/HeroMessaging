using System.Reflection;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Processing;
using Microsoft.Extensions.DependencyInjection;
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
        await using var processor = new CommandProcessor(provider);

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
