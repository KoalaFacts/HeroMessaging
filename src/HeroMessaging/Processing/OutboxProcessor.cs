#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing;
/// <summary>
/// Represents the outbox processor type.
/// </summary>

public class OutboxProcessor : PollingBackgroundServiceBase<OutboxWorkItem>, IOutboxProcessor, IAsyncDisposable
{
    private static readonly TimeSpan ExternalLeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LocalPollInterval = TimeSpan.FromMilliseconds(100);
    private readonly IOutboxStorage _outboxStorage;
    private readonly IExternalOutboxStorage? _externalStorage;
    private readonly ExternalOutboxDelivery? _externalDelivery;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _stopTimedOut;
    private readonly int _maxExternalDeliveries;
    private int _externalClaimsInFlight;
    private bool _fastExternalPoll; // Latched for the current poll, even if a delivery finishes before delay selection.
    private long _lastLocalPoll;
    private bool _hasPolledLocal;
    private long _processedMessages;
    private long _failedMessages;
    private long _lastProcessedTicks; // UtcTicks of the last successful delivery; 0 until one succeeds.
    /// <summary>
    /// Represents service provider.
    /// </summary>
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxProcessor"/> class.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresDynamicCode("Dynamic external outbox serializer dispatch uses MakeGenericMethod. Use OutboxProcessor.CreateAot(...) with AddGeneratedSerializationDispatcher() for NativeAOT.")]
    [RequiresUnreferencedCode("Dynamic external outbox serializer dispatch uses MakeGenericMethod. Use OutboxProcessor.CreateAot(...) with AddGeneratedSerializationDispatcher() for NativeAOT.")]
#endif
    public OutboxProcessor(
        IOutboxStorage outboxStorage,
        IServiceProvider serviceProvider,
        ILogger<OutboxProcessor> logger,
        TimeProvider timeProvider,
        IMessageTransport? transport = null,
        IMessageSerializer? messageSerializer = null,
        ProcessingOptions? processingOptions = null)
        : this(outboxStorage, serviceProvider, logger, timeProvider, transport, messageSerializer, processingOptions, ExternalOutboxSerializerInvokerCache.Get)
    {
    }

    private OutboxProcessor(
        IOutboxStorage outboxStorage,
        IServiceProvider serviceProvider,
        ILogger<OutboxProcessor> logger,
        TimeProvider timeProvider,
        IMessageTransport? transport,
        IMessageSerializer? messageSerializer,
        ProcessingOptions? processingOptions,
        Func<Type, Func<IMessageSerializer, IMessage, CancellationToken, ValueTask<byte[]>>>? dynamicSerializerFactory)
        : base(logger, timeProvider, maxDegreeOfParallelism: Environment.ProcessorCount, boundedCapacity: 100)
    {
        var configuredMaxDeliveries = processingOptions?.ExternalOutboxMaxConcurrency ?? 4;
        CompatibilityHelpers.ThrowIfNegativeOrZero(configuredMaxDeliveries);
        _maxExternalDeliveries = Math.Min(configuredMaxDeliveries, Environment.ProcessorCount);
        _outboxStorage = outboxStorage;
        _externalStorage = outboxStorage as IExternalOutboxStorage;
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (_externalStorage?.SupportsExternalClaims == true && transport is IConfirmedQueueTransport confirmedTransport && messageSerializer is not null)
        {
            _externalDelivery = new ExternalOutboxDelivery(
                _externalStorage,
                confirmedTransport,
                messageSerializer,
                _timeProvider,
                logger,
                _serviceProvider.GetService<IMessageSerializationDispatcher>(),
                dynamicSerializerFactory);
        }
    }

#if NETCOREAPP3_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible <see cref="OutboxProcessor"/> that avoids dynamic <c>MakeGenericMethod</c> dispatch.
    /// Register <see cref="IMessageSerializationDispatcher"/> via <c>AddGeneratedSerializationDispatcher()</c> for concrete-type external serialization.
    /// </summary>
    public static OutboxProcessor CreateAot(
        IOutboxStorage outboxStorage,
        IServiceProvider serviceProvider,
        ILogger<OutboxProcessor> logger,
        TimeProvider timeProvider,
        IMessageTransport? transport = null,
        IMessageSerializer? messageSerializer = null,
        ProcessingOptions? processingOptions = null) =>
        new(outboxStorage, serviceProvider, logger, timeProvider, transport, messageSerializer, processingOptions, dynamicSerializerFactory: null);
#endif
    /// <summary>
    /// Executes publish to outbox async.
    /// </summary>

    public async Task PublishToOutboxAsync(IMessage message, OutboxOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new OutboxOptions();

        ValidateExternalAddress(options);

        var entry = await _outboxStorage.AddAsync(message, options, cancellationToken);

        // Trigger immediate processing for high priority messages
        if (!IsExternal(options) && options.Priority > 5)
        {
            await SubmitWorkItemAsync(new OutboxWorkItem(entry), cancellationToken);
        }
    }
    private static bool IsExternal(OutboxOptions options) => OutboxAddressValidator.IsExternal(options);

    private void ValidateExternalAddress(OutboxOptions options)
    {
        OutboxAddressValidator.Validate(options);
        if (!IsExternal(options))
            return;
        if (_externalDelivery is null)
            throw new NotSupportedException("External outbox delivery requires leased storage, a confirmed queue transport, and a message serializer.");
        if (options.Topic is not null && !_externalDelivery.CanPublish)
            throw new NotSupportedException($"Publishing an outbox entry to a topic requires a transport that implements {nameof(IConfirmedPublishTransport)} (for example the RabbitMQ transport).");
    }

    /// <summary>
    /// Gets is running.
    /// </summary>

    public new bool IsRunning => base.IsRunning;

    /// <summary>
    /// Stops polling and waits for in-flight deliveries until the host's shutdown deadline.
    /// </summary>
    public new async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await base.StopAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            _stopTimedOut = true;
            Logger.LogWarning("Outbox processor did not drain before the host shutdown deadline");
        }
    }

    Task IOutboxProcessor.StopAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);

    /// <summary>
    /// Disposes the processor without waiting again after a host shutdown deadline has expired.
    /// </summary>
    public new async ValueTask DisposeAsync()
    {
        if (_stopTimedOut)
            return;

        await base.DisposeAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }

    ValueTask IAsyncDisposable.DisposeAsync() => DisposeAsync();
    /// <summary>
    /// Gets the counts this processor instance has observed since it was created (they are not persisted and are not shared between hosts).
    /// Processed counts entries this processor delivered and marked processed (for an external entry: the transport confirmed the send and
    /// the entry was completed under this processor's lease). Failed counts every failed delivery attempt, including attempts that are
    /// retried later. <see cref="IOutboxProcessorMetrics.LastProcessedTime"/> is <see langword="null"/> until the first success.
    /// <see cref="IOutboxProcessorMetrics.PendingMessages"/> is not tracked by the processor and is always 0; use
    /// <see cref="IOutboxStorage.GetPendingCountAsync"/> for the stored backlog.
    /// </summary>

    public IOutboxProcessorMetrics GetMetrics()
    {
        var lastProcessedTicks = Interlocked.Read(ref _lastProcessedTicks);
        return new OutboxProcessorMetrics
        {
            PendingMessages = 0,
            ProcessedMessages = Interlocked.Read(ref _processedMessages),
            FailedMessages = Interlocked.Read(ref _failedMessages),
            LastProcessedTime = lastProcessedTicks == 0 ? null : new DateTimeOffset(lastProcessedTicks, TimeSpan.Zero)
        };
    }

    private void RecordProcessed()
    {
        Interlocked.Increment(ref _processedMessages);
        var ticks = _timeProvider.GetUtcNow().UtcTicks;
        // Keep the latest time when concurrent deliveries finish out of order.
        var seen = Interlocked.Read(ref _lastProcessedTicks);
        while (seen < ticks)
        {
            var previous = Interlocked.CompareExchange(ref _lastProcessedTicks, ticks, seen);
            if (previous == seen)
                break;
            seen = previous;
        }
    }

    private void RecordFailedAttempt() => Interlocked.Increment(ref _failedMessages);
    /// <summary>
    /// Represents the outbox processor metrics type.
    /// </summary>

    private class OutboxProcessorMetrics : IOutboxProcessorMetrics
    {
        public long PendingMessages { get; init; }
        public long ProcessedMessages { get; init; }
        public long FailedMessages { get; init; }
        /// <summary>
        /// Gets last processed time.
        /// </summary>
        public DateTimeOffset? LastProcessedTime { get; init; }
    }
    /// <summary>
    /// Executes get service name.
    /// </summary>

    protected override string GetServiceName() => "Outbox processor";
    /// <summary>
    /// Avoid a fixed delay between external deliveries while preserving the idle polling interval.
    /// </summary>
    protected override TimeSpan GetPollingDelay(bool hasWork)
    {
        if (_fastExternalPoll)
            return TimeSpan.FromMilliseconds(25);

        return base.GetPollingDelay(hasWork);
    }
    /// <summary>
    /// Executes poll for work items async.
    /// </summary>

    protected override async Task<IEnumerable<OutboxWorkItem>> PollForWorkItemsAsync(CancellationToken cancellationToken)
    {
        if (_externalStorage is null)
        {
            var pending = await _outboxStorage.GetPendingAsync(100, cancellationToken);
            return pending.Select(static entry => new OutboxWorkItem(entry));
        }

        var shouldPollLocal = !_hasPolledLocal || TimeProvider.GetElapsedTime(_lastLocalPoll) >= LocalPollInterval;
        var work = new List<OutboxWorkItem>();
        if (shouldPollLocal)
        {
            var local = await _externalStorage.GetLocalPendingAsync(100, cancellationToken);
            work.AddRange(local.Select(static entry => new OutboxWorkItem(entry)));
            _lastLocalPoll = TimeProvider.GetTimestamp();
            _hasPolledLocal = true;
        }
        _fastExternalPoll = false;
        if (!_externalStorage.SupportsExternalClaims || _externalDelivery is null)
            return work;

        if (Volatile.Read(ref _externalClaimsInFlight) >= _maxExternalDeliveries)
        {
            _fastExternalPoll = work.Count == 0;
            return work;
        }

        Interlocked.Increment(ref _externalClaimsInFlight);
        try
        {
            var claims = await _externalStorage.ClaimExternalAsync(1, ExternalLeaseDuration, cancellationToken);
            if (claims.Count == 0)
                Interlocked.Decrement(ref _externalClaimsInFlight);
            else
            {
                _fastExternalPoll = work.Count == 0;
                work.Insert(0, new OutboxWorkItem(claims[0].Entry, claims[0].Token));
            }
            return work;
        }
        catch
        {
            _fastExternalPoll = false;
            Interlocked.Decrement(ref _externalClaimsInFlight);
            throw;
        }
    }
    /// <summary>
    /// Executes process work item async.
    /// </summary>

    protected override async Task ProcessWorkItemAsync(OutboxWorkItem work)
    {
        var entry = work.Entry;
        if (work.LeaseToken is Guid token)
        {
            try
            {
                var outcome = await _externalDelivery!.DeliverAsync(entry, token, _shutdown.Token);
                if (outcome == ExternalDeliveryOutcome.Delivered)
                    RecordProcessed();
                else if (outcome == ExternalDeliveryOutcome.Failed)
                    RecordFailedAttempt();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "External outbox state could not be updated for {EntryId}; its lease will expire for retry", entry.Id);
            }
            finally
            {
                Interlocked.Decrement(ref _externalClaimsInFlight);
            }
            return;
        }

        if (IsExternal(entry.Options))
        {
            RecordFailedAttempt();
            await _outboxStorage.MarkFailedAsync(entry.Id, "External outbox destinations are not supported.");
            Logger.LogError("Outbox entry {EntryId} has an unsupported external destination", entry.Id);
            return;
        }

        try
        {
            // Mark as processing to prevent duplicate processing
            entry.Status = OutboxStatus.Processing;

            await ScopedMessagingExecutor.DispatchAsync(_serviceProvider, entry.Message, Logger, "outbox", _shutdown.Token);

            if (await _outboxStorage.MarkProcessedAsync(entry.Id))
                RecordProcessed();

            Logger.LogInformation("Outbox entry {EntryId} processed successfully", entry.Id);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            await _outboxStorage.UpdateRetryCountAsync(entry.Id, entry.RetryCount, _timeProvider.GetUtcNow());
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error processing outbox entry {EntryId}", entry.Id);
            RecordFailedAttempt();

            entry.RetryCount++;

            if (entry.RetryCount >= entry.Options.MaxRetries)
            {
                await _outboxStorage.MarkFailedAsync(entry.Id, ex.Message);
                Logger.LogError("Outbox entry {EntryId} failed after {RetryCount} retries",
                    entry.Id, entry.RetryCount);
            }
            else
            {
                var delay = entry.Options.RetryDelay ?? RetryDelayCalculator.CalculateWithoutJitter(entry.RetryCount);
                var nextRetry = _timeProvider.GetUtcNow().Add(delay);

                await _outboxStorage.UpdateRetryCountAsync(entry.Id, entry.RetryCount, nextRetry);

                Logger.LogWarning("Outbox entry {EntryId} will be retried at {NextRetry} (attempt {RetryCount}/{MaxRetries})",
                    entry.Id, nextRetry, entry.RetryCount, entry.Options.MaxRetries);
            }
        }
    }
}
