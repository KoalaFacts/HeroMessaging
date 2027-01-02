using System.Collections.Concurrent;
using System.Threading;
using HeroMessaging.Abstractions.Policies;

namespace HeroMessaging.Policies;

/// <summary>
/// Token Bucket rate limiter implementation.
/// Allows controlled bursts while maintaining a steady-state rate.
/// </summary>
/// <remarks>
/// The Token Bucket algorithm works by maintaining a bucket of tokens.
/// Tokens are added at a fixed rate (RefillRate), and each request consumes one or more tokens.
/// When the bucket is empty, requests are either queued or rejected based on configuration.
/// Thread-safe for concurrent access.
/// </remarks>
public sealed class TokenBucketRateLimiter : IRateLimiter, IDisposable
{
    private readonly TokenBucketOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly TokenBucket _globalBucket;
    private readonly ConcurrentDictionary<string, TokenBucket>? _scopedBuckets;
#if NET9_0_OR_GREATER
    private readonly Lock _evictionLock = new();
#else
    private readonly object _evictionLock = new();
#endif
    private bool _disposed;

    internal int ScopedBucketCount => _scopedBuckets?.Count ?? 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenBucketRateLimiter"/> class.
    /// </summary>
    /// <param name="options">Configuration options for the rate limiter.</param>
    /// <param name="timeProvider">Time provider for testability. If null, uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when options contain invalid values.</exception>
    public TokenBucketRateLimiter(TokenBucketOptions options, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        _timeProvider = timeProvider ?? TimeProvider.System;
        _globalBucket = new TokenBucket(_options, _timeProvider);

        if (_options.EnableScoping)
        {
            _scopedBuckets = new ConcurrentDictionary<string, TokenBucket>();
        }
    }

    /// <inheritdoc />
    public ValueTask<RateLimitResult> AcquireAsync(
        string? key = null,
        int permits = 1,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
            return FromException(new ObjectDisposedException(nameof(TokenBucketRateLimiter)));

        if (permits <= 0)
        {
            return FromException(new ArgumentOutOfRangeException(nameof(permits), permits, "Permits must be positive."));
        }

        if (cancellationToken.IsCancellationRequested)
            return FromCanceled(cancellationToken);

        var bucket = GetBucket(key);
        return bucket.AcquireAsync(permits, cancellationToken);
    }

    private static ValueTask<RateLimitResult> FromCanceled(CancellationToken cancellationToken) =>
        FromException(new OperationCanceledException(cancellationToken));

    private static ValueTask<RateLimitResult> FromException(Exception exception) =>
#if NET5_0_OR_GREATER
        ValueTask.FromException<RateLimitResult>(exception);
#else
        new(Task.FromException<RateLimitResult>(exception));
#endif

    /// <inheritdoc />
    public RateLimiterStatistics GetStatistics(string? key = null)
    {
        if (Volatile.Read(ref _disposed))
            throw new ObjectDisposedException(nameof(TokenBucketRateLimiter));

        var bucket = key != null && _scopedBuckets != null && _scopedBuckets.TryGetValue(key, out var scopedBucket)
            ? scopedBucket
            : _globalBucket;

        return bucket.GetStatistics();
    }

    /// <summary>
    /// Releases resources used by the rate limiter.
    /// </summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed)) return;

        Volatile.Write(ref _disposed, true);
        _globalBucket?.Dispose();

        if (_scopedBuckets != null)
        {
            lock (_evictionLock)
            {
                foreach (var kvp in _scopedBuckets)
                {
                    kvp.Value.Dispose();
                }
                _scopedBuckets.Clear();
            }
        }
    }

    private TokenBucket GetBucket(string? key)
    {
        if (key == null || !_options.EnableScoping || _scopedBuckets == null)
        {
            return _globalBucket;
        }

        if (_scopedBuckets.TryGetValue(key, out var existing))
        {
            existing.Touch();
            return existing;
        }

        lock (_evictionLock)
        {
            if (Volatile.Read(ref _disposed))
            {
                return _globalBucket;
            }

            if (_scopedBuckets.TryGetValue(key, out existing))
            {
                existing.Touch();
                return existing;
            }

            while (_scopedBuckets.Count >= _options.MaxScopedKeys)
            {
                string? oldestKey = null;
                var oldestTicks = long.MaxValue;
                foreach (var kvp in _scopedBuckets)
                {
                    var accessTicks = kvp.Value.LastAccessTicks;
                    if (accessTicks <= oldestTicks)
                    {
                        oldestTicks = accessTicks;
                        oldestKey = kvp.Key;
                    }
                }

                if (oldestKey is null || !_scopedBuckets.TryRemove(oldestKey, out _))
                {
                    break;
                }
            }

            var created = new TokenBucket(_options, _timeProvider);
            _scopedBuckets[key] = created;
            return created;
        }
    }
}
