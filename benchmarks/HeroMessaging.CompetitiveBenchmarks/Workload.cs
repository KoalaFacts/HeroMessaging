using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using MassTransit;

namespace HeroMessaging.CompetitiveBenchmarks;

public abstract record BenchmarkCommand : ICommand
{
    public Guid MessageId { get; init; } = new("d94b1be6-2689-4fb6-b9e0-14bb05de98b0");
    public DateTimeOffset Timestamp { get; init; } = new(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public Dictionary<string, object>? Metadata { get; init; }
}

public sealed record CompetitiveCommand : BenchmarkCommand
{
    public long Seed { get; init; } = 7;
    public CompletionGate? Gate { get; init; }
}

public sealed record UnhandledCommand : BenchmarkCommand;

public sealed record CompetitiveEvent : IEvent
{
    public Guid MessageId { get; init; } = new("c51888f0-991a-4de2-b3d9-e93f601d7a4f");
    public DateTimeOffset Timestamp { get; init; } = new(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public Dictionary<string, object>? Metadata { get; init; }
    public long Seed { get; init; } = 7;
    public CompletionGate? Gate { get; init; }
}

public sealed class CompletionGate
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public readonly record struct WorkSnapshot(long Completed, long Checksum);

public sealed class BenchmarkWork
{
    // Independently calculated for seed 7 and sixteen multiply/add steps.
    public const long ExpectedPerCommandChecksum = -7003726383735274993;
    private long _completed;
    private long _checksum;

    public WorkSnapshot Snapshot => new(Volatile.Read(ref _completed), Volatile.Read(ref _checksum));

    public Task ExecuteAsync(CompetitiveCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (command.Gate is { } gate)
            return ExecuteGatedAsync(command, gate, cancellationToken);

        Execute(command);
        return Task.CompletedTask;
    }

    private async Task ExecuteGatedAsync(CompetitiveCommand command, CompletionGate gate, CancellationToken cancellationToken)
    {
        gate.Started.TrySetResult();
        await gate.Released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        Execute(command);
    }

    private void Execute(CompetitiveCommand command)
    {
        var value = command.Seed;
        for (var index = 0; index < 16; index++)
            value = unchecked(value * 31 + index);

        Interlocked.Add(ref _checksum, value);
        Interlocked.Increment(ref _completed);
    }

    public WorkSnapshot RequireCompleted(WorkSnapshot before, long expectedCount)
    {
        var after = Snapshot;
        var actual = new WorkSnapshot(after.Completed - before.Completed, unchecked(after.Checksum - before.Checksum));
        if (actual.Completed != expectedCount || actual.Checksum != unchecked(ExpectedPerCommandChecksum * expectedCount))
            throw new InvalidOperationException($"Handler work incomplete: expected {expectedCount} commands with the expected checksum, observed {actual.Completed} commands and checksum {actual.Checksum}.");

        return actual;
    }
}

public sealed class EventFanOutWork
{
    public const int HandlersPerEvent = 3;
    public const long ExpectedPerHandlerChecksum = BenchmarkWork.ExpectedPerCommandChecksum;
    private long _completed;
    private long _checksum;
    private long _targetCount = long.MaxValue;
    private TaskCompletionSource? _targetReached;

    public WorkSnapshot Snapshot => new(Volatile.Read(ref _completed), Volatile.Read(ref _checksum));

    public Task ExecuteAsync(CompetitiveEvent @event, int handlerIndex, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (@event.Gate is { } gate)
            return ExecuteGatedAsync(@event, gate, handlerIndex, cancellationToken);

        Execute(@event);
        return Task.CompletedTask;
    }

    private async Task ExecuteGatedAsync(CompetitiveEvent @event, CompletionGate gate, int handlerIndex, CancellationToken cancellationToken)
    {
        if (handlerIndex == 1)
            gate.Started.TrySetResult();
        await gate.Released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        Execute(@event);
    }

    private void Execute(CompetitiveEvent @event)
    {
        var value = @event.Seed;
        for (var index = 0; index < 16; index++)
            value = unchecked(value * 31 + index);

        Interlocked.Add(ref _checksum, value);
        var count = Interlocked.Increment(ref _completed);
        if (count >= Volatile.Read(ref _targetCount))
            Volatile.Read(ref _targetReached)?.TrySetResult();
    }

    public async Task WaitForCountAsync(long targetCount, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _completed) >= targetCount)
            return;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _targetReached, tcs);
        Volatile.Write(ref _targetCount, targetCount);
        try
        {
            if (Volatile.Read(ref _completed) >= targetCount)
                return;

            await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _targetCount, long.MaxValue);
            Volatile.Write(ref _targetReached, null);
        }
    }

    public WorkSnapshot RequireCompleted(WorkSnapshot before, long expectedEventCount)
    {
        var expectedDeliveries = expectedEventCount * HandlersPerEvent;
        var after = Snapshot;
        var actual = new WorkSnapshot(after.Completed - before.Completed, unchecked(after.Checksum - before.Checksum));
        if (actual.Completed != expectedDeliveries || actual.Checksum != unchecked(ExpectedPerHandlerChecksum * expectedDeliveries))
            throw new InvalidOperationException($"Event fan-out work incomplete: expected {expectedDeliveries} handler deliveries with the expected checksum, observed {actual.Completed} deliveries and checksum {actual.Checksum}.");

        return actual;
    }
}

public sealed class HeroCommandHandler(BenchmarkWork work) : ICommandHandler<CompetitiveCommand>
{
    public Task HandleAsync(CompetitiveCommand command, CancellationToken cancellationToken) =>
        work.ExecuteAsync(command, cancellationToken);
}

public sealed class MassTransitCommandConsumer(BenchmarkWork work) : IConsumer<CompetitiveCommand>
{
    public Task Consume(ConsumeContext<CompetitiveCommand> context) =>
        work.ExecuteAsync(context.Message, context.CancellationToken);
}

public sealed class WolverineCommandHandler(BenchmarkWork work)
{
    public Task Handle(CompetitiveCommand command, CancellationToken cancellationToken) =>
        work.ExecuteAsync(command, cancellationToken);
}

public sealed class HeroEventHandler1(EventFanOutWork work) : IEventHandler<CompetitiveEvent>
{
    public Task HandleAsync(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 1, cancellationToken);
}
public sealed class HeroEventHandler2(EventFanOutWork work) : IEventHandler<CompetitiveEvent>
{
    public Task HandleAsync(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 2, cancellationToken);
}
public sealed class HeroEventHandler3(EventFanOutWork work) : IEventHandler<CompetitiveEvent>
{
    public Task HandleAsync(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 3, cancellationToken);
}

public sealed class MassTransitEventConsumer1(EventFanOutWork work) : IConsumer<CompetitiveEvent>
{
    public Task Consume(ConsumeContext<CompetitiveEvent> context) => work.ExecuteAsync(context.Message, 1, context.CancellationToken);
}
public sealed class MassTransitEventConsumer2(EventFanOutWork work) : IConsumer<CompetitiveEvent>
{
    public Task Consume(ConsumeContext<CompetitiveEvent> context) => work.ExecuteAsync(context.Message, 2, context.CancellationToken);
}
public sealed class MassTransitEventConsumer3(EventFanOutWork work) : IConsumer<CompetitiveEvent>
{
    public Task Consume(ConsumeContext<CompetitiveEvent> context) => work.ExecuteAsync(context.Message, 3, context.CancellationToken);
}

public sealed class WolverineEventHandler1(EventFanOutWork work)
{
    public Task Handle(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 1, cancellationToken);
}
public sealed class WolverineEventHandler2(EventFanOutWork work)
{
    public Task Handle(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 2, cancellationToken);
}
public sealed class WolverineEventHandler3(EventFanOutWork work)
{
    public Task Handle(CompetitiveEvent @event, CancellationToken cancellationToken) => work.ExecuteAsync(@event, 3, cancellationToken);
}
