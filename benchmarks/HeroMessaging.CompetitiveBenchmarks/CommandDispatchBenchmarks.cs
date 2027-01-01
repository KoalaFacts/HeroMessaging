using BenchmarkDotNet.Attributes;
using HeroMessaging.Abstractions;

namespace HeroMessaging.CompetitiveBenchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("InProcessCommandDispatch")]
public class CommandDispatchBenchmarks
{
    private ProviderHarness _hero = null!;
    private ProviderHarness _massTransit = null!;
    private ProviderHarness _wolverine = null!;
    private readonly CompetitiveCommand _command = new();
    private long _heroAttempts;
    private long _massTransitAttempts;
    private long _wolverineAttempts;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _hero = await ProviderHarness.CreateAsync("hero").ConfigureAwait(false);
        _massTransit = await ProviderHarness.CreateAsync("masstransit").ConfigureAwait(false);
        _wolverine = await ProviderHarness.CreateAsync("wolverine").ConfigureAwait(false);
        await _hero.SendAsync(_command, CancellationToken.None).ConfigureAwait(false);
        await _massTransit.SendAsync(_command, CancellationToken.None).ConfigureAwait(false);
        await _wolverine.SendAsync(_command, CancellationToken.None).ConfigureAwait(false);
        _hero.Work.RequireCompleted(default, 1);
        _massTransit.Work.RequireCompleted(default, 1);
        _wolverine.Work.RequireCompleted(default, 1);
    }

    [Benchmark(Baseline = true, Description = "MassTransit 8.5.12 scoped mediator Send (handler complete)")]
    public Task MassTransitSend()
    {
        _massTransitAttempts++;
        return _massTransit.Mediator!.Send(_command, CancellationToken.None);
    }

    [Benchmark(Description = "Wolverine IMessageBus InvokeAsync (handler complete)")]
    public Task WolverineInvoke()
    {
        _wolverineAttempts++;
        return _wolverine.Wolverine!.InvokeAsync(_command, CancellationToken.None);
    }

    [Benchmark(Description = "HeroMessaging public SendAsync (handler complete)")]
    public Task HeroMessagingSend()
    {
        _heroAttempts++;
        return _hero.Hero!.SendAsync(_command, CancellationToken.None);
    }

    [Benchmark(Description = "HeroMessaging typed SendCommandAsync (handler complete)")]
    public Task HeroMessagingTypedSend()
    {
        _heroAttempts++;
        return _hero.Hero!.SendCommandAsync(_command, CancellationToken.None);
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        try
        {
            var afterSetup = new WorkSnapshot(1, BenchmarkWork.ExpectedPerCommandChecksum);
            _hero.Work.RequireCompleted(afterSetup, _heroAttempts);
            _massTransit.Work.RequireCompleted(afterSetup, _massTransitAttempts);
            _wolverine.Work.RequireCompleted(afterSetup, _wolverineAttempts);
        }
        finally
        {
            await _hero.DisposeAsync().ConfigureAwait(false);
            await _massTransit.DisposeAsync().ConfigureAwait(false);
            await _wolverine.DisposeAsync().ConfigureAwait(false);
        }
    }
}
