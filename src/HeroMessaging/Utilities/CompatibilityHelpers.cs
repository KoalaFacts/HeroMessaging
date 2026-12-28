using System.Runtime.CompilerServices;

namespace HeroMessaging.Utilities;

internal static class CompatibilityHelpers
{
#if !NET6_0_OR_GREATER
    [ThreadStatic]
    private static Random? _threadRandom;

    internal static Random SharedRandom()
    {
        var instance = _threadRandom;
        if (instance is null)
        {
            instance = new Random(unchecked(Environment.TickCount * 31 + Thread.CurrentThread.ManagedThreadId));
            _threadRandom = instance;
        }

        return instance;
    }
#else
    internal static Random SharedRandom() => Random.Shared;
#endif

    public static void ThrowIfNull(object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(argument, paramName);
#else
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }
#endif
    }

    public static void ThrowIfNegativeOrZero(int value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, paramName);
#else
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be greater than zero.");
        }
#endif
    }

    public static void ThrowIfNegative(int value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(value, paramName);
#else
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be non-negative.");
        }
#endif
    }

    public static ValueTask CompletedValueTask =>
#if NET5_0_OR_GREATER
        ValueTask.CompletedTask;
#else
        default;
#endif

    public static ValueTask<T> FromResult<T>(T result)
    {
#if NET5_0_OR_GREATER
        return ValueTask.FromResult(result);
#else
        return new ValueTask<T>(result);
#endif
    }

    public static ValueTask FromCanceled(CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        return ValueTask.FromCanceled(cancellationToken);
#else
        return new ValueTask(Task.FromCanceled(cancellationToken));
#endif
    }

    public static ValueTask<T> FromCanceled<T>(CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        return ValueTask.FromCanceled<T>(cancellationToken);
#else
        return new ValueTask<T>(Task.FromCanceled<T>(cancellationToken));
#endif
    }

    public static Task CancelAsync(this CancellationTokenSource cts)
    {
#if NET8_0_OR_GREATER
        return cts.CancelAsync();
#else
        cts.Cancel();
        return Task.CompletedTask;
#endif
    }

    public static Task DelayAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        return Task.Delay(delay, timeProvider, cancellationToken);
#else
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        if (delay == TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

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

    public static Task WaitAsync(this Task task, CancellationToken cancellationToken)
    {
#if NET6_0_OR_GREATER
        return task.WaitAsync(cancellationToken);
#else
        if (task.IsCompleted)
        {
            return task;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return task;
        }

        return WaitCoreAsync(task, cancellationToken);

        static async Task WaitCoreAsync(Task t, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetResult(true), tcs))
            {
                var completed = await Task.WhenAny(t, tcs.Task).ConfigureAwait(false);
                if (completed != t)
                {
                    throw new OperationCanceledException(ct);
                }
            }

            await t.ConfigureAwait(false);
        }
#endif
    }

    public static Task<TResult> WaitAsync<TResult>(this Task<TResult> task, CancellationToken cancellationToken)
    {
#if NET6_0_OR_GREATER
        return task.WaitAsync(cancellationToken);
#else
        if (task.IsCompleted)
        {
            return task;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TResult>(cancellationToken);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return task;
        }

        return WaitCoreAsync(task, cancellationToken);

        static async Task<TResult> WaitCoreAsync(Task<TResult> t, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetResult(true), tcs))
            {
                var completed = await Task.WhenAny(t, tcs.Task).ConfigureAwait(false);
                if (completed != t)
                {
                    throw new OperationCanceledException(ct);
                }
            }

            return await t.ConfigureAwait(false);
        }
#endif
    }

    public static Task WaitAsync(this Task task, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
#if NET6_0_OR_GREATER
        return task.WaitAsync(timeout, cancellationToken);
#else
        if (task.IsCompleted)
        {
            return task;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return WaitCoreAsync(task, timeout, cancellationToken);

        static async Task WaitCoreAsync(Task t, TimeSpan delay, CancellationToken ct)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(delay, delayCts.Token);
            var completed = await Task.WhenAny(t, delayTask).ConfigureAwait(false);
            if (completed == t)
            {
                delayCts.Cancel();
                await t.ConfigureAwait(false);
                return;
            }

            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"The operation has timed out after {delay}.");
        }
#endif
    }

    public static bool IsEnumDefined<TEnum>(TEnum value) where TEnum : struct, Enum
    {
#if NET5_0_OR_GREATER
        return Enum.IsDefined(value);
#else
        return Enum.IsDefined(typeof(TEnum), value);
#endif
    }

    public static void SetCanceled<T>(this TaskCompletionSource<T> tcs, CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        tcs.SetCanceled(cancellationToken);
#else
        tcs.SetCanceled();
#endif
    }

    public static bool Contains(this string? text, string value, StringComparison comparison)
    {
#if NETSTANDARD2_0
        return text?.IndexOf(value, comparison) >= 0;
#else
        return text?.Contains(value, comparison) ?? false;
#endif
    }
}
