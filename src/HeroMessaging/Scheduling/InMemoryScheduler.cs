using HeroMessaging.Utilities;
using System.Collections.Concurrent;
using System.Threading;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Scheduling;

namespace HeroMessaging.Scheduling;

/// <summary>
/// In-memory message scheduler using System.Threading.Timer for delayed delivery.
/// </summary>
/// <remarks>
/// This scheduler is designed for development and testing scenarios. Scheduled messages
/// are not persisted and will be lost if the process restarts. For production use,
/// consider using a storage-backed scheduler.
///
/// Performance characteristics:
/// - Scheduling operation: O(1), less than 100 microseconds
/// - Memory usage: ~200 bytes per scheduled message
/// - Supports concurrent operations via ConcurrentDictionary
/// </remarks>
public sealed class InMemoryScheduler : IMessageScheduler, IDisposable
{
    private static readonly Task<IReadOnlyList<ScheduledMessageInfo>> EmptyPendingTask =
        Task.FromResult<IReadOnlyList<ScheduledMessageInfo>>(Array.Empty<ScheduledMessageInfo>());
    private static readonly Task<long> ZeroTask = Task.FromResult(0L);
    private readonly IMessageDeliveryHandler _deliveryHandler;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, ScheduledEntry> _scheduledMessages;
    private readonly ConcurrentDictionary<long, Task> _activeTasks = new();
    private long _nextTaskId;
    private readonly CancellationTokenSource _disposeCts = new();
#if NET9_0_OR_GREATER
    private readonly Lock _disposeLock = new();
#else
    private readonly object _disposeLock = new();
#endif
    private bool _disposed;
    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryScheduler"/> class.
    /// </summary>

    public InMemoryScheduler(IMessageDeliveryHandler deliveryHandler, TimeProvider timeProvider)
    {
        _deliveryHandler = deliveryHandler ?? throw new ArgumentNullException(nameof(deliveryHandler));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _scheduledMessages = new ConcurrentDictionary<Guid, ScheduledEntry>();
    }
    /// <summary>
    /// Executes schedule async.
    /// </summary>

    public Task<ScheduleResult> ScheduleAsync<T>(
        T message,
        TimeSpan delay,
        SchedulingOptions? options = null,
        CancellationToken cancellationToken = default) where T : IMessage
    {
        if (message == null) throw new ArgumentNullException(nameof(message));
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay), "Delay cannot be negative");

        var now = _timeProvider.GetUtcNow();
        var deliverAt = now.Add(delay);
        return ScheduleAsyncInternal(message, deliverAt, now, options, cancellationToken);
    }
    /// <summary>
    /// Executes schedule async.
    /// </summary>

    public Task<ScheduleResult> ScheduleAsync<T>(
        T message,
        DateTimeOffset deliverAt,
        SchedulingOptions? options = null,
        CancellationToken cancellationToken = default) where T : IMessage
    {
        if (message == null) throw new ArgumentNullException(nameof(message));

        var now = _timeProvider.GetUtcNow();
        // Allow a small tolerance (1 second) for timing issues, but reject significantly past times
        if (deliverAt < now.AddSeconds(-1)) throw new ArgumentException("Delivery time cannot be in the past", nameof(deliverAt));

        return ScheduleAsyncInternal(message, deliverAt, now, options, cancellationToken);
    }
    /// <summary>
    /// Executes schedule async internal.
    /// </summary>

    private Task<ScheduleResult> ScheduleAsyncInternal<T>(
        T message,
        DateTimeOffset deliverAt,
        DateTimeOffset now,
        SchedulingOptions? options,
        CancellationToken cancellationToken) where T : IMessage
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var scheduleId = Guid.NewGuid();
        var scheduledMessage = new ScheduledMessage
        {
            ScheduleId = scheduleId,
            Message = message,
            DeliverAt = deliverAt,
            Options = options ?? new SchedulingOptions(),
            ScheduledAt = now
        };

        var delay = deliverAt - now;
        var dueTime = delay > TimeSpan.Zero ? delay : TimeSpan.Zero;

        // Create timer for delivery - pass scheduleId via state parameter
        var timer = new Timer(
            callback: TimerCallback,
            state: scheduleId,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        var entry = new ScheduledEntry
        {
            ScheduledMessage = scheduledMessage,
            Timer = timer,
            Status = ScheduledMessageStatus.Pending
        };

        if (!_scheduledMessages.TryAdd(scheduleId, entry))
        {
            timer.Dispose();
            return Task.FromResult(ScheduleResult.Failed("Failed to schedule message (duplicate schedule ID)"));
        }

        timer.Change(dueTime, Timeout.InfiniteTimeSpan);
        return Task.FromResult(ScheduleResult.Successful(scheduleId, deliverAt));
    }
    /// <summary>
    /// Executes cancel scheduled async.
    /// </summary>

    public Task<bool> CancelScheduledAsync(Guid scheduleId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_scheduledMessages.TryRemove(scheduleId, out var entry))
        {
            // Only cancel if still pending
            if (entry.Status == ScheduledMessageStatus.Pending)
            {
                entry.Timer?.Dispose();
                entry.Status = ScheduledMessageStatus.Cancelled;
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }
    /// <summary>
    /// Executes get scheduled async.
    /// </summary>

    public Task<ScheduledMessageInfo?> GetScheduledAsync(Guid scheduleId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_scheduledMessages.TryGetValue(scheduleId, out var entry))
        {
            var info = CreateMessageInfo(entry);
            return Task.FromResult<ScheduledMessageInfo?>(info);
        }

        return Task.FromResult<ScheduledMessageInfo?>(null);
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    internal int ActiveBackgroundTaskCount => _activeTasks.Count;

    /// <summary>
    /// Executes get pending async.
    /// </summary>
    public Task<IReadOnlyList<ScheduledMessageInfo>> GetPendingAsync(
        ScheduledMessageQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_scheduledMessages.IsEmpty)
            return EmptyPendingTask;

        var offset = query?.Offset ?? 0;
        var limit = query?.Limit ?? 0;
        var skipped = 0;
        List<ScheduledMessageInfo>? result = null;

        foreach (var kvp in _scheduledMessages)
        {
            var entry = kvp.Value;
            if (entry.Status != ScheduledMessageStatus.Pending)
                continue;

            if (query is not null)
            {
                if (query.Status.HasValue && entry.Status != query.Status.Value)
                    continue;

                if (!string.IsNullOrEmpty(query.Destination) && entry.ScheduledMessage.Options.Destination != query.Destination)
                    continue;

                if (!string.IsNullOrEmpty(query.MessageType) && entry.ScheduledMessage.Message.GetType().Name != query.MessageType)
                    continue;

                if (query.DeliverAfter.HasValue && entry.ScheduledMessage.DeliverAt < query.DeliverAfter.Value)
                    continue;

                if (query.DeliverBefore.HasValue && entry.ScheduledMessage.DeliverAt > query.DeliverBefore.Value)
                    continue;

                if (offset > 0 && skipped < offset)
                {
                    skipped++;
                    continue;
                }
            }

            (result ??= []).Add(CreateMessageInfo(entry));

            if (limit > 0 && result.Count >= limit)
                break;
        }

        return result is null ? EmptyPendingTask : Task.FromResult<IReadOnlyList<ScheduledMessageInfo>>(result);
    }
    /// <summary>
    /// Executes get pending count async.
    /// </summary>

    public Task<long> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_scheduledMessages.IsEmpty)
            return ZeroTask;

        long count = 0;
        foreach (var kvp in _scheduledMessages)
        {
            if (kvp.Value.Status == ScheduledMessageStatus.Pending)
                count++;
        }

        return count == 0 ? ZeroTask : Task.FromResult(count);
    }

    private void TimerCallback(object? state)
    {
        if (state is Guid scheduleId)
        {
            // Execute delivery on thread pool to avoid blocking timer thread
            // Track the task until completion so Dispose can drain active tasks without leaking finished ones.
            TrackBackgroundTask(() => DeliverScheduledMessage(scheduleId));
        }
    }

    private void TrackBackgroundTask(Func<Task> work)
    {
        var id = Interlocked.Increment(ref _nextTaskId);
        var tracked = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                _activeTasks.TryRemove(id, out _);
            }
        });

        if (!tracked.IsCompleted)
        {
            _activeTasks[id] = tracked;
            if (tracked.IsCompleted)
            {
                _activeTasks.TryRemove(id, out _);
            }
        }
    }

    private async Task DeliverScheduledMessage(Guid scheduleId)
    {
        if (Volatile.Read(ref _disposed)) return;

        if (_scheduledMessages.TryGetValue(scheduleId, out var entry))
        {
            // Check if still pending (might have been cancelled)
            if (entry.Status != ScheduledMessageStatus.Pending)
            {
                return;
            }

            try
            {
                await _deliveryHandler.DeliverAsync(entry.ScheduledMessage);
                entry.Status = ScheduledMessageStatus.Delivered;
            }
            catch (Exception ex)
            {
                entry.Status = ScheduledMessageStatus.Failed;
                entry.ErrorMessage = ex.Message;
                await _deliveryHandler.HandleDeliveryFailureAsync(scheduleId, ex);
            }
            finally
            {
                entry.Timer?.Dispose();

                if (Volatile.Read(ref _disposed))
                {
                    _scheduledMessages.TryRemove(scheduleId, out _);
                }
                else
                {
                    // Clean up delivered or failed messages after a short delay.
                    // Run the wrapper with CancellationToken.None so disposal cancellation still removes the entry
                    // and releases its active-task slot cleanly.
                    TrackBackgroundTask(async () =>
                    {
                        try
                        {
                            await CompatibilityHelpers.DelayAsync(TimeSpan.FromSeconds(60), _timeProvider, _disposeCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Cleanup cancelled due to disposal - remove immediately
                        }
                        catch (ObjectDisposedException)
                        {
                            // Dispose completed before reading _disposeCts.Token - remove immediately
                        }
                        finally
                        {
                            _scheduledMessages.TryRemove(scheduleId, out _);
                        }
                    });
                }
            }
        }
    }
    /// <summary>
    /// Executes create message info.
    /// </summary>

    private static ScheduledMessageInfo CreateMessageInfo(ScheduledEntry entry)
    {
        return new ScheduledMessageInfo
        {
            ScheduleId = entry.ScheduledMessage.ScheduleId,
            MessageId = entry.ScheduledMessage.Message.MessageId,
            MessageType = entry.ScheduledMessage.Message.GetType().Name,
            DeliverAt = entry.ScheduledMessage.DeliverAt,
            ScheduledAt = entry.ScheduledMessage.ScheduledAt,
            Status = entry.Status,
            Destination = entry.ScheduledMessage.Options.Destination,
            Priority = entry.ScheduledMessage.Options.Priority,
            ErrorMessage = entry.ErrorMessage
        };
    }
    /// <summary>
    /// Executes throw if disposed.
    /// </summary>

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed))
        {
            throw new ObjectDisposedException(nameof(InMemoryScheduler));
        }
    }
    /// <summary>
    /// Executes dispose.
    /// </summary>

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (Volatile.Read(ref _disposed)) return;
            Volatile.Write(ref _disposed, true);

            // Cancel any pending cleanup tasks to prevent them from keeping the process alive
            _disposeCts.Cancel();

            // Dispose all timers to prevent new deliveries
            foreach (var kvp in _scheduledMessages)
            {
                kvp.Value.Timer?.Dispose();
            }

            // Wait for all active background tasks (delivery and cleanup) to complete
            // Use a hard grace period as user requested
            List<Task>? backgroundTasksSnapshot = null;
            foreach (var kvp in _activeTasks)
            {
                (backgroundTasksSnapshot ??= []).Add(kvp.Value);
            }

            if (backgroundTasksSnapshot is not null)
            {
                try
                {
                    // Grace period: 10 seconds for all background tasks to complete after cancellation
                    if (!Task.WaitAll([.. backgroundTasksSnapshot], TimeSpan.FromSeconds(10)))
                    {
                        // Timeout - some tasks didn't complete within grace period
                        // In production, we'd log this
                    }
                }
                catch (AggregateException)
                {
                    // Ignore exceptions during disposal (tasks may have been cancelled)
                }
            }

            _activeTasks.Clear();
            _scheduledMessages.Clear();
            _disposeCts.Dispose();
        }
    }

    private sealed class ScheduledEntry
    {
        public ScheduledMessage ScheduledMessage { get; init; } = null!;
        public Timer? Timer { get; init; }
        public ScheduledMessageStatus Status { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
