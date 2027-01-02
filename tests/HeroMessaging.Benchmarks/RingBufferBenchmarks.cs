using BenchmarkDotNet.Attributes;
using HeroMessaging.RingBuffer.WaitStrategies;

namespace HeroMessaging.Benchmarks;

public class WaitStrategyBenchmarks
{
    private readonly SleepingWaitStrategy _sleeping = new();
    private readonly YieldingWaitStrategy _yielding = new();

    [Benchmark(Baseline = true)]
    public long Sleeping() => _sleeping.WaitFor(42);

    [Benchmark]
    public long Yielding() => _yielding.WaitFor(42);
}
