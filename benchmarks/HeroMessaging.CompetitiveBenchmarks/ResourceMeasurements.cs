using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;

namespace HeroMessaging.CompetitiveBenchmarks;

internal sealed record ResourceOptions(string Provider, string Scenario, int Count, int LatencyCount, int Warmup, int Concurrency)
{
    public static ResourceOptions Parse(string[] args)
    {
        if (args.Length < 2 || args.Length % 2 != 0)
            throw new ArgumentException("Use --resource hero|masstransit|wolverine [--scenario command|command-typed|concurrent|fanout] [--count N] [--latency-count N] [--warmup N] [--concurrency N].");

        ProviderHarness.ValidateName(args[1]);
        var scenario = "command";
        var values = new Dictionary<string, int>
        {
            ["--count"] = 100_000,
            ["--latency-count"] = 10_000,
            ["--warmup"] = 10_000,
            ["--concurrency"] = 8
        };
        var seen = new HashSet<string>();
        for (var index = 2; index < args.Length; index += 2)
        {
            var option = args[index];
            if (!seen.Add(option))
                throw new ArgumentException($"Duplicate resource option: {option}.");

            if (option == "--scenario")
            {
                scenario = args[index + 1];
                if (scenario is not ("command" or "command-typed" or "concurrent" or "fanout"))
                    throw new ArgumentException($"Invalid scenario: {scenario}. Expected command, command-typed, concurrent, or fanout.");
                continue;
            }

            if (!values.ContainsKey(option)
                || !int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                throw new ArgumentException($"Invalid resource option: {option}.");

            values[option] = value;
        }

        RequireRange(values["--count"], 1, 1_000_000, "--count");
        RequireRange(values["--latency-count"], 0, 100_000, "--latency-count");
        RequireRange(values["--warmup"], 0, 100_000, "--warmup");
        RequireRange(values["--concurrency"], 1, 64, "--concurrency");
        return new ResourceOptions(args[1], scenario, values["--count"], values["--latency-count"], values["--warmup"], values["--concurrency"]);
    }

    private static void RequireRange(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, $"Expected {minimum} through {maximum}.");
    }
}

internal sealed record ResourceBatchResult(
    long Completed, long ExpectedCompleted, long Checksum, long ExpectedChecksum,
    double ElapsedMilliseconds, double CompletedPerSecond, double CpuMilliseconds,
    double CpuNanosecondsPerCompletedUnit, long AllocatedBytes,
    double AllocatedBytesPerCompletedUnit, int[] GcCollections);

internal sealed record LatencyBatchResult(
    long Completed, long ExpectedCompleted, long Checksum, long ExpectedChecksum,
    double P50Nanoseconds, double P95Nanoseconds, double P99Nanoseconds);

internal static class ResourceMeasurements
{
    public static async Task<object> RunAsync(ResourceOptions options)
    {
        RequireConsistentProcessView();
        await using var harness = await ProviderHarness.CreateAsync(options.Provider).ConfigureAwait(false);
        using var process = Process.GetCurrentProcess();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var beforeWarmup = ObserveWorkingSet(process);
        if (options.Scenario == "fanout")
        {
            var evt = new CompetitiveEvent();
            if (options.Warmup > 0)
            {
                await RunEventFanOutAsync(harness, evt, options.Warmup, deadline.Token).ConfigureAwait(false);
                harness.EventWork.RequireCompleted(default, options.Warmup);
            }

            var afterWarmup = ObserveWorkingSet(process);
            var resourceBatch = await MeasureFanOutResourcesAsync(harness, evt, options.Count, process, deadline.Token).ConfigureAwait(false);
            var afterResourceBatch = ObserveWorkingSet(process);
            var latencyBatch = options.LatencyCount > 0 && !harness.EventPublishRequiresExternalWait
                ? await MeasureFanOutLatencyAsync(harness, evt, options.LatencyCount, deadline.Token).ConfigureAwait(false)
                : null;
            var afterLatencyBatch = ObserveWorkingSet(process);
            return BuildReport(harness, options,
                "In-process 3-handler event fan-out; one publisher; singleton handlers/consumers; HeroMessaging PublishAndWaitAsync, MassTransit Mediator.Publish, Wolverine PublishAsync+WaitForCountAsync.",
                beforeWarmup, afterWarmup, afterResourceBatch, afterLatencyBatch, process.PeakWorkingSet64,
                resourceBatch, latencyBatch);
        }

        var command = new CompetitiveCommand();
        var useTyped = options.Scenario == "command-typed";
        for (var index = 0; index < options.Warmup; index++)
        {
            if (useTyped)
                await harness.SendTypedAsync(command, deadline.Token).ConfigureAwait(false);
            else
                await harness.SendAsync(command, deadline.Token).ConfigureAwait(false);
        }

        harness.Work.RequireCompleted(default, options.Warmup);
        var afterCmdWarmup = ObserveWorkingSet(process);
        var cmdResourceBatch = options.Scenario == "concurrent"
            ? await MeasureConcurrentResourcesAsync(harness, command, options.Count, options.Concurrency, process, deadline.Token).ConfigureAwait(false)
            : await MeasureResourcesAsync(harness, command, options.Count, useTyped, process, deadline.Token).ConfigureAwait(false);
        var afterCmdResourceBatch = ObserveWorkingSet(process);
        var cmdLatencyBatch = options.LatencyCount > 0
            ? await MeasureLatencyAsync(harness, command, options.LatencyCount, useTyped, deadline.Token).ConfigureAwait(false)
            : null;
        var afterCmdLatencyBatch = ObserveWorkingSet(process);

        var scope = options.Scenario switch
        {
            "concurrent" => $"In-process concurrent command dispatch; {options.Concurrency} callers; synchronous CPU handler; singleton handler/consumer.",
            "command-typed" => "In-process monomorphic typed command dispatch (HeroMessaging SendCommandAsync); one caller; synchronous CPU handler; singleton handler/consumer.",
            _ => "In-process command dispatch; one caller; synchronous CPU handler; singleton handler/consumer; no broker, serialization, or durability."
        };
        return BuildReport(harness, options, scope,
            beforeWarmup, afterCmdWarmup, afterCmdResourceBatch, afterCmdLatencyBatch, process.PeakWorkingSet64,
            cmdResourceBatch, cmdLatencyBatch);
    }

    private static object BuildReport(
        ProviderHarness harness, ResourceOptions options, string scope,
        long beforeWarmup, long afterWarmup, long afterResourceBatch, long afterLatencyBatch, long peakWorkingSet,
        ResourceBatchResult resourceBatch, LatencyBatchResult? latencyBatch) =>
        new
        {
            Scope = scope,
            Evidence = "Observations only; no superiority verdict. Shared-host smoke runs are not performance acceptance evidence.",
            Metadata = CreateMetadata(harness),
            Options = options,
            ResourceBatch = resourceBatch,
            LatencyBatch = latencyBatch,
            WorkingSetObservations = new
            {
                BeforeWarmupBytes = beforeWarmup,
                AfterWarmupBytes = afterWarmup,
                AfterResourceBatchBytes = afterResourceBatch,
                AfterLatencyBatchBytes = afterLatencyBatch,
                ProcessLifetimePeakBytesObservedAtEnd = peakWorkingSet,
                Interpretation = "Whole process samples and lifetime peak; not retained heap, steady-state memory, or library-attributable memory."
            }
        };

    private static async Task<ResourceBatchResult> MeasureResourcesAsync(
        ProviderHarness harness, CompetitiveCommand command, int count, bool useTyped, Process process, CancellationToken cancellationToken)
    {
        var before = harness.Work.Snapshot;
        var collectionsBefore = ReadCollections();
        var cpuBefore = process.TotalProcessorTime;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        for (var index = 0; index < count; index++)
        {
            if (useTyped)
                await harness.SendTypedAsync(command, cancellationToken).ConfigureAwait(false);
            else
                await harness.SendAsync(command, cancellationToken).ConfigureAwait(false);
        }

        var ended = Stopwatch.GetTimestamp();
        return FinishCommandBatch(harness, before, count, collectionsBefore, cpuBefore, allocatedBefore, started, ended, process);
    }

    private static async Task<ResourceBatchResult> MeasureConcurrentResourcesAsync(
        ProviderHarness harness, CompetitiveCommand command, int count, int concurrency, Process process, CancellationToken cancellationToken)
    {
        var before = harness.Work.Snapshot;
        var collectionsBefore = ReadCollections();
        var cpuBefore = process.TotalProcessorTime;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();

        var remaining = count;
        var workers = new Task[concurrency];
        for (var worker = 0; worker < concurrency; worker++)
        {
            workers[worker] = Task.Run(async () =>
            {
                while (Interlocked.Decrement(ref remaining) >= 0)
                    await harness.SendAsync(command, cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        var ended = Stopwatch.GetTimestamp();
        return FinishCommandBatch(harness, before, count, collectionsBefore, cpuBefore, allocatedBefore, started, ended, process);
    }

    private static ResourceBatchResult FinishCommandBatch(
        ProviderHarness harness, WorkSnapshot before, int count, int[] collectionsBefore,
        TimeSpan cpuBefore, long allocatedBefore, long started, long ended, Process process)
    {
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var cpuElapsed = process.TotalProcessorTime - cpuBefore;
        var collections = ReadCollections();
        for (var generation = 0; generation < collections.Length; generation++)
            collections[generation] -= collectionsBefore[generation];

        var actual = harness.Work.RequireCompleted(before, count);
        var elapsed = Stopwatch.GetElapsedTime(started, ended);
        return new ResourceBatchResult(actual.Completed, count, actual.Checksum, unchecked(BenchmarkWork.ExpectedPerCommandChecksum * count),
            elapsed.TotalMilliseconds, actual.Completed / elapsed.TotalSeconds, cpuElapsed.TotalMilliseconds,
            cpuElapsed.TotalMilliseconds * 1_000_000 / actual.Completed, allocatedBytes,
            (double)allocatedBytes / actual.Completed, collections);
    }

    private static async Task<ResourceBatchResult> MeasureFanOutResourcesAsync(
        ProviderHarness harness, CompetitiveEvent @event, int count, Process process, CancellationToken cancellationToken)
    {
        var before = harness.EventWork.Snapshot;
        var collectionsBefore = ReadCollections();
        var cpuBefore = process.TotalProcessorTime;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();

        await RunEventFanOutAsync(harness, @event, count, cancellationToken).ConfigureAwait(false);

        var ended = Stopwatch.GetTimestamp();
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var cpuElapsed = process.TotalProcessorTime - cpuBefore;
        var collections = ReadCollections();
        for (var generation = 0; generation < collections.Length; generation++)
            collections[generation] -= collectionsBefore[generation];

        var actual = harness.EventWork.RequireCompleted(before, count);
        var expectedDeliveries = (long)count * EventFanOutWork.HandlersPerEvent;
        var elapsed = Stopwatch.GetElapsedTime(started, ended);
        return new ResourceBatchResult(actual.Completed, expectedDeliveries, actual.Checksum,
            unchecked(EventFanOutWork.ExpectedPerHandlerChecksum * expectedDeliveries),
            elapsed.TotalMilliseconds, actual.Completed / elapsed.TotalSeconds, cpuElapsed.TotalMilliseconds,
            cpuElapsed.TotalMilliseconds * 1_000_000 / actual.Completed, allocatedBytes,
            (double)allocatedBytes / actual.Completed, collections);
    }

    private static async Task RunEventFanOutAsync(ProviderHarness harness, CompetitiveEvent @event, int count, CancellationToken cancellationToken)
    {
        var startCompleted = harness.EventWork.Snapshot.Completed;
        for (var index = 0; index < count; index++)
            await harness.PublishEventAsync(@event, cancellationToken).ConfigureAwait(false);

        if (harness.EventPublishRequiresExternalWait)
            await harness.EventWork.WaitForCountAsync(startCompleted + (long)count * EventFanOutWork.HandlersPerEvent, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LatencyBatchResult> MeasureLatencyAsync(
        ProviderHarness harness, CompetitiveCommand command, int count, bool useTyped, CancellationToken cancellationToken)
    {
        var samples = new long[count];
        var before = harness.Work.Snapshot;
        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            if (useTyped)
                await harness.SendTypedAsync(command, cancellationToken).ConfigureAwait(false);
            else
                await harness.SendAsync(command, cancellationToken).ConfigureAwait(false);
            samples[index] = Stopwatch.GetTimestamp() - started;
        }

        var actual = harness.Work.RequireCompleted(before, count);
        Array.Sort(samples);
        return new LatencyBatchResult(actual.Completed, count, actual.Checksum, unchecked(BenchmarkWork.ExpectedPerCommandChecksum * count),
            PercentileNanoseconds(samples, 0.50), PercentileNanoseconds(samples, 0.95), PercentileNanoseconds(samples, 0.99));
    }

    private static async Task<LatencyBatchResult> MeasureFanOutLatencyAsync(
        ProviderHarness harness, CompetitiveEvent @event, int count, CancellationToken cancellationToken)
    {
        var samples = new long[count];
        var before = harness.EventWork.Snapshot;
        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            await harness.PublishEventAsync(@event, cancellationToken).ConfigureAwait(false);
            samples[index] = Stopwatch.GetTimestamp() - started;
        }

        var actual = harness.EventWork.RequireCompleted(before, count);
        var expectedDeliveries = (long)count * EventFanOutWork.HandlersPerEvent;
        Array.Sort(samples);
        return new LatencyBatchResult(actual.Completed, expectedDeliveries, actual.Checksum,
            unchecked(EventFanOutWork.ExpectedPerHandlerChecksum * expectedDeliveries),
            PercentileNanoseconds(samples, 0.50), PercentileNanoseconds(samples, 0.95), PercentileNanoseconds(samples, 0.99));
    }

    private static double PercentileNanoseconds(long[] sortedSamples, double percentile) =>
        sortedSamples[(int)Math.Ceiling(sortedSamples.Length * percentile) - 1] * (1_000_000_000.0 / Stopwatch.Frequency);

    private static int[] ReadCollections() => [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];

    private static void RequireConsistentProcessView()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var stat = File.ReadAllText("/proc/self/stat");
        var procPid = int.Parse(stat.AsSpan(0, stat.IndexOf(' ')), CultureInfo.InvariantCulture);
        if (procPid != Environment.ProcessId)
            throw new InvalidOperationException("Process metrics unavailable: the Linux PID namespace and /proc mount use different process IDs. Run with matching PID namespace and proc views to avoid reporting another process's CPU or memory.");
    }

    private static long ObserveWorkingSet(Process process)
    {
        process.Refresh();
        return process.WorkingSet64;
    }

    private static object CreateMetadata(ProviderHarness harness) => new
    {
        Provider = harness.Name,
        ObservedUtc = DateTimeOffset.UtcNow,
        Runtime = RuntimeInformation.FrameworkDescription,
        RuntimeVersion = Environment.Version.ToString(),
        RuntimeInformation.OSDescription,
        OSArchitecture = RuntimeInformation.OSArchitecture.ToString(),
        ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
        Environment.ProcessId,
        AvailableProcessorCount = Environment.ProcessorCount,
        GCSettings.IsServerGC,
        GcLatencyMode = GCSettings.LatencyMode.ToString(),
        Stopwatch.Frequency,
        BuildConfiguration = typeof(Program).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration,
        HarnessAssembly = InformationalVersion(typeof(Program).Assembly),
        SelectedProviderAssembly = DescribeAssembly(harness.SelectedProviderAssembly),
        PinnedPackages = new
        {
            MassTransit = InformationalVersion(typeof(MassTransit.IBus).Assembly),
            WolverineFx = InformationalVersion(typeof(Wolverine.IMessageBus).Assembly),
            BenchmarkDotNet = InformationalVersion(typeof(BenchmarkDotNet.Attributes.BenchmarkAttribute).Assembly),
            MicrosoftExtensionsDependencyInjection = InformationalVersion(typeof(Microsoft.Extensions.DependencyInjection.ServiceProvider).Assembly)
        }
    };

    private static string? InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private static object DescribeAssembly(Assembly assembly) => new
    {
        assembly.GetName().Name,
        InformationalVersion = InformationalVersion(assembly)
    };
}
