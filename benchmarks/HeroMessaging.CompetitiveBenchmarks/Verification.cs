namespace HeroMessaging.CompetitiveBenchmarks;

internal sealed record VerificationResult(string Provider, bool Verified, string Detail);
internal sealed record VerificationReport(bool Verified, string NegativeControl, VerificationResult[] Results);

internal static class Verification
{
    public static async Task<VerificationReport> RunAsync(string negativeControl)
    {
        if (negativeControl is not ("none" or "missing-work" or "early-completion" or "missing-handler"))
            throw new ArgumentException("Unknown verification negative control.", nameof(negativeControl));

        // Observe all attempts even if one fails, without hiding arbitrary exceptions
        // behind a catch-all clause. This path runs only during harness verification.
        var attempts = new[] { "hero", "masstransit", "wolverine" }
            .Select(name => (Name: name, VerificationTask: VerifyProviderAsync(name, negativeControl)))
            .ToArray();

        await Task.WhenAll(attempts.Select(attempt => attempt.VerificationTask.ContinueWith(
            static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default))).ConfigureAwait(false);

        var results = attempts.Select(attempt =>
        {
            if (attempt.VerificationTask.IsCompletedSuccessfully)
                return new VerificationResult(attempt.Name, true, "P01 command, P02 concurrent (8 callers), P05 3-handler fan-out, and gated completion verified.");

            var exception = attempt.VerificationTask.Exception?.GetBaseException();
            var detail = exception is null ? "Verification was cancelled." : $"{exception.GetType().Name}: {exception.Message}";
            return new VerificationResult(attempt.Name, false, detail);
        }).ToArray();

        return new VerificationReport(results.All(result => result.Verified), negativeControl, results);
    }

    private static async Task VerifyProviderAsync(string name, string negativeControl)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var harness = await ProviderHarness.CreateAsync(name, timeout.Token).ConfigureAwait(false);
        if (negativeControl == "missing-handler")
            await harness.SendUnhandledAsync(timeout.Token).ConfigureAwait(false);

        var command = new CompetitiveCommand();
        var before = harness.Work.Snapshot;
        for (var index = 0; index < 4; index++)
        {
            if (negativeControl != "missing-work")
                await harness.SendAsync(command, timeout.Token).ConfigureAwait(false);
        }

        harness.Work.RequireCompleted(before, 4);
        await VerifyGatedCompletionAsync(harness, negativeControl == "early-completion", timeout.Token).ConfigureAwait(false);

        // P02: verify concurrent command dispatch (8 callers, 80 commands).
        var beforeConcurrent = harness.Work.Snapshot;
        var concurrentTasks = Enumerable.Range(0, 8)
            .Select(async _ =>
            {
                for (var i = 0; i < 10; i++)
                    await harness.SendAsync(command, timeout.Token).ConfigureAwait(false);
            });
        await Task.WhenAll(concurrentTasks).ConfigureAwait(false);
        harness.Work.RequireCompleted(beforeConcurrent, 80);

        // P05: verify 3-handler event fan-out (4 events -> 12 deliveries).
        var beforeFanOut = harness.EventWork.Snapshot;
        var evt = new CompetitiveEvent();
        for (var index = 0; index < 4; index++)
            await harness.PublishEventAsync(evt, timeout.Token).ConfigureAwait(false);
        if (harness.EventPublishRequiresExternalWait)
            await harness.EventWork.WaitForCountAsync(beforeFanOut.Completed + 4 * EventFanOutWork.HandlersPerEvent, timeout.Token).ConfigureAwait(false);
        harness.EventWork.RequireCompleted(beforeFanOut, 4);
    }

    private static async Task VerifyGatedCompletionAsync(ProviderHarness harness, bool returnEarly, CancellationToken cancellationToken)
    {
        var gate = new CompletionGate();
        var before = harness.Work.Snapshot;
        var actualDispatch = harness.SendAsync(new CompetitiveCommand { Gate = gate }, cancellationToken);
        var observedDispatch = returnEarly ? Task.CompletedTask : actualDispatch;
        try
        {
            await gate.Started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (observedDispatch.IsCompleted || harness.Work.Snapshot != before)
                throw new InvalidOperationException("Dispatch completed before the gated handler completed its work.");
        }
        finally
        {
            gate.Released.TrySetResult();
            await actualDispatch.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await observedDispatch.ConfigureAwait(false);
        harness.Work.RequireCompleted(before, 1);
    }
}
