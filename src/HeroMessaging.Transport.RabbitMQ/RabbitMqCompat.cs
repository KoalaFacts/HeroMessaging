namespace HeroMessaging.Transport.RabbitMQ;

internal static class RabbitMqCompat
{
    public static ValueTask CompletedValueTask =>
#if NET5_0_OR_GREATER
        ValueTask.CompletedTask;
#else
        default;
#endif

    public static void ThrowIfNullOrWhiteSpace(string? argument, string paramName)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(argument, paramName);
#else
        if (argument is null)
            throw new ArgumentNullException(paramName);
        if (string.IsNullOrWhiteSpace(argument))
            throw new ArgumentException("The value cannot be an empty string or composed entirely of whitespace.", paramName);
#endif
    }

    public static int Clamp(int value, int min, int max) =>
#if NETSTANDARD2_0
        Math.Max(min, Math.Min(max, value));
#else
        Math.Clamp(value, min, max);
#endif

    public static long Clamp(long value, long min, long max) =>
#if NETSTANDARD2_0
        Math.Max(min, Math.Min(max, value));
#else
        Math.Clamp(value, min, max);
#endif

    public static Task CancelAsync(CancellationTokenSource cts)
    {
#if NET8_0_OR_GREATER
        return cts.CancelAsync();
#else
        cts.Cancel();
        return Task.CompletedTask;
#endif
    }

    public static Task DelayAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        return Task.Delay(delay, timeProvider, cancellationToken);
#else
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (delay == TimeSpan.Zero)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = timeProvider.CreateTimer(
            static state => ((TaskCompletionSource<bool>)state).TrySetResult(true),
            tcs,
            delay,
            Timeout.InfiniteTimeSpan);
        var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(
                static state =>
                {
                    var (source, token) = ((TaskCompletionSource<bool>, CancellationToken))state;
                    source.TrySetCanceled(token);
                },
                (tcs, cancellationToken))
            : default;

        return WaitAndDisposeAsync(tcs.Task, timer, registration);

        static async Task WaitAndDisposeAsync(Task task, ITimer timerToDispose, CancellationTokenRegistration reg)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            finally
            {
                reg.Dispose();
                timerToDispose.Dispose();
            }
        }
#endif
    }

    public static Task WaitAsync(Task task, CancellationToken cancellationToken)
    {
#if NET6_0_OR_GREATER
        return task.WaitAsync(cancellationToken);
#else
        if (task.IsCompleted || !cancellationToken.CanBeCanceled)
            return task;
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        return WaitCoreAsync(task, cancellationToken);

        static async Task WaitCoreAsync(Task t, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetResult(true), tcs))
            {
                var completed = await Task.WhenAny(t, tcs.Task).ConfigureAwait(false);
                if (completed != t)
                    throw new OperationCanceledException(ct);
            }

            await t.ConfigureAwait(false);
        }
#endif
    }
}
