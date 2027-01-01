using System.Runtime.CompilerServices;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Utilities;

namespace HeroMessaging.Idempotency;

/// <summary>
/// Tracks infrastructure-level exceptions (such as transaction begin/commit/rollback failures) that must never be
/// cached as deterministic business failures by <see cref="Decorators.IdempotencyDecorator"/>.
/// </summary>
internal static class IdempotencyFailureClassifier
{
#if NETSTANDARD2_0
    private static readonly ConditionalWeakTable<Exception, object> NonCacheableFailures = new();
#else
    private static readonly ConditionalWeakTable<Exception, object> NonCacheableFailures = [];
#endif
    private static readonly object Marker = new();

    public static void MarkNonCacheable(Exception exception)
    {
        CompatibilityHelpers.ThrowIfNull(exception);
#if NETSTANDARD2_0
        NonCacheableFailures.GetValue(exception, static _ => Marker);
#else
        NonCacheableFailures.AddOrUpdate(exception, Marker);
#endif
    }

    public static bool IsNonCacheable(Exception exception)
        => NonCacheableFailures.TryGetValue(exception, out _);
}

/// <summary>
/// Idempotency store wrapper that holds success records back while a <see cref="IdempotencyCommitScope"/> is active,
/// so a cached success is only written after the surrounding business transaction has committed.
/// </summary>
/// <remarks>
/// Without an active scope every call passes straight through. Failure records are written immediately: an
/// idempotent failure rolls the transaction back, so caching it cannot hide committed work.
/// </remarks>
internal sealed class CommitDeferredIdempotencyStore(IIdempotencyStore inner) : IIdempotencyStore
{
    internal IIdempotencyStore Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));

    public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default)
        => Inner.GetAsync(idempotencyKey, cancellationToken);

    public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        if (IdempotencyCommitScope.Current is { } scope &&
            scope.TryDefer(ct => Inner.StoreSuccessAsync(idempotencyKey, result, ttl, ct)))
        {
            return default;
        }

        return Inner.StoreSuccessAsync(idempotencyKey, result, ttl, cancellationToken);
    }

    public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl,
        CancellationToken cancellationToken = default)
        => Inner.StoreFailureAsync(idempotencyKey, exception, ttl, cancellationToken);

    public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default)
        => Inner.ExistsAsync(idempotencyKey, cancellationToken);

    public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
        => Inner.CleanupExpiredAsync(cancellationToken);
}

/// <summary>
/// Ambient scope opened around a business transaction. Success records written through
/// <see cref="CommitDeferredIdempotencyStore"/> inside it are kept until <see cref="CompleteAsync"/> runs after commit;
/// if the transaction fails, they are dropped so a redelivery runs the handler again.
/// </summary>
/// <remarks>
/// Nested scopes (a handler sending another transactional command) join the outermost scope, so records are written
/// only after the outermost transaction commits. Once ended, a scope refuses further deferrals so background work
/// that captured the caller's <see cref="ExecutionContext"/> can never silently enqueue into a dead scope.
/// </remarks>
internal sealed class IdempotencyCommitScope
{
    private static readonly AsyncLocal<IdempotencyCommitScope?> Ambient = new();
#if NET9_0_OR_GREATER
    private readonly Lock _gate = new();
#else
    private readonly object _gate = new();
#endif
    private readonly Queue<Func<CancellationToken, ValueTask>> _pending = new();
    private bool _closed;

    private IdempotencyCommitScope()
    {
    }

    /// <summary>The active (not yet ended) scope in the current async flow, if any.</summary>
    public static IdempotencyCommitScope? Current
        => Ambient.Value is { } scope && !Volatile.Read(ref scope._closed) ? scope : null;

    /// <summary>
    /// Clears any inherited ambient scope on the current async flow (for example at asynchronous dispatch
    /// boundaries like <see cref="Processing.EventBus"/> workers that run independent transactions).
    /// </summary>
    public static void ClearAmbient()
    {
        if (Ambient.Value is not null)
        {
            Ambient.Value = null;
        }
    }

    /// <summary>
    /// Suspends the current ambient scope without allocating an <see cref="AsyncLocal{T}"/> copy-on-write frame
    /// when no scope is active.
    /// </summary>
    public static IdempotencyCommitScope? SuspendAmbient()
    {
        var previous = Ambient.Value;
        if (previous is not null)
        {
            Ambient.Value = null;
        }

        return previous;
    }

    /// <summary>
    /// Restores a scope previously returned by <see cref="SuspendAmbient"/>.
    /// </summary>
    public static void RestoreAmbient(IdempotencyCommitScope? previous)
    {
        if (previous is not null)
        {
            Ambient.Value = previous;
        }
    }

    /// <summary>
    /// Opens a scope, or returns <see langword="null"/> when an active outer scope is already present (the outer one owns the writes).
    /// </summary>
    public static IdempotencyCommitScope? Begin()
    {
        if (Current is not null)
        {
            return null;
        }

        var scope = new IdempotencyCommitScope();
        Ambient.Value = scope;
        return scope;
    }

    /// <summary>Ends the scope for the current async flow without writing anything.</summary>
    public static void End(IdempotencyCommitScope? scope)
    {
        if (scope is null)
        {
            return;
        }

        lock (scope._gate)
        {
            Volatile.Write(ref scope._closed, true);
        }

        if (ReferenceEquals(Ambient.Value, scope))
        {
            Ambient.Value = null;
        }
    }

    internal bool TryDefer(Func<CancellationToken, ValueTask> write)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            _pending.Enqueue(write);
            return true;
        }
    }

    /// <summary>
    /// Writes the held success records after commit. A store outage at this point is swallowed: the work is committed,
    /// and a missing record only means a redelivery runs the handler again (the at-least-once behaviour without idempotency).
    /// </summary>
    public async ValueTask CompleteAsync()
    {
        Func<CancellationToken, ValueTask>[] writes;
        lock (_gate)
        {
            Volatile.Write(ref _closed, true);
            if (_pending.Count == 0)
            {
                return;
            }

            writes = [.. _pending];
            _pending.Clear();
        }

        foreach (var write in writes)
        {
            try
            {
                await write(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ErrorClassifier.IsCritical(ex))
            {
                // Best effort after commit; see remarks above.
            }
        }
    }
}
