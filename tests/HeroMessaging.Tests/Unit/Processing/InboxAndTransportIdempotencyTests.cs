using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Configuration;
using HeroMessaging.Idempotency;
using HeroMessaging.Idempotency.KeyGeneration;
using HeroMessaging.Processing;
using HeroMessaging.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

/// <summary>
/// R13 step 3b-2b (F18): verifies idempotency integration for Inbox processing and transport consumers.
/// </summary>
[Trait("Category", "Unit")]
public sealed class InboxAndTransportIdempotencyTests
{
    // --- Inbox + Idempotency (6 tests) ---

    [Fact]
    public async Task Inbox_WithIdempotency_CrashBeforeMarkProcessed_RedeliverySkipsCommandHandlerAndMarksProcessed()
    {
        var handlerCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICommandHandler<TestCommand>>(new CountingCommandHandler(() => Interlocked.Increment(ref handlerCalls)));
        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithInbox()
            .WithIdempotency();

        var innerStorage = new InMemoryInboxStorage(TimeProvider.System);
        var failingStorage = new FailFirstMarkProcessedInboxStorage(innerStorage, failCount: 1);
        services.AddSingleton<IInboxStorage>(failingStorage);

        await using var provider = services.BuildServiceProvider();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var command = new TestCommand { MessageId = Guid.NewGuid() };

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(await inbox.ProcessIncomingAsync(command, cancellationToken: TestContext.Current.CancellationToken));

            var entry = await WaitForInboxStatusAsync(innerStorage, command.MessageId.ToString(), InboxStatus.Processed, TimeSpan.FromSeconds(10));
            Assert.Equal(InboxStatus.Processed, entry?.Status);
            Assert.Equal(1, Volatile.Read(ref handlerCalls));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Inbox_WithIdempotency_EventPartialFanOutTransientFailure_RetrySkipsAlreadySucceededHandler()
    {
        var firstCalls = 0;
        var secondCalls = 0;
        var firstKeyExistedBeforeSecondAttempt = false;
        var retryRecordedByInbox = false;
        var @event = new TestEvent { MessageId = Guid.NewGuid() };
        var firstKey = $"idempotency:{@event.MessageId}:handler:{typeof(FirstFanOutEventHandler).FullName}";

        IIdempotencyStore? storeRef = null;
        InboxProcessor? inboxRef = null;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IEventHandler<TestEvent>>(new FirstFanOutEventHandler(() => Interlocked.Increment(ref firstCalls)));
        services.AddSingleton<IEventHandler<TestEvent>>(new SecondFanOutEventHandler(async () =>
        {
            var attempt = Interlocked.Increment(ref secondCalls);
            if (attempt == 1)
            {
                // IOException bypasses EventBus RetryDecorator (ErrorClassifier.IsTransient == false)
                // yet is treated as transient by DefaultIdempotencyPolicy and InboxProcessor.TryScheduleRetry.
                throw new IOException("downstream unavailable");
            }

            firstKeyExistedBeforeSecondAttempt = await storeRef!.ExistsAsync(firstKey, TestContext.Current.CancellationToken);
            retryRecordedByInbox = inboxRef!.TransientFailureCount > 0;
        }));
        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithEventBus()
            .WithInbox()
            .WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IInboxStorage>();
        storeRef = provider.GetRequiredService<IIdempotencyStore>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        inboxRef = Assert.IsType<InboxProcessor>(inbox);

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(await inbox.ProcessIncomingAsync(@event, cancellationToken: TestContext.Current.CancellationToken));

            var entry = await WaitForInboxStatusAsync(storage, @event.MessageId.ToString(), InboxStatus.Processed, TimeSpan.FromSeconds(10));
            Assert.Equal(InboxStatus.Processed, entry?.Status);
            Assert.True(retryRecordedByInbox);
            Assert.True(firstKeyExistedBeforeSecondAttempt);
            Assert.Equal(1, Volatile.Read(ref firstCalls));
            Assert.Equal(2, Volatile.Read(ref secondCalls));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Inbox_WithIdempotency_WhenInboxDeduplicationDisabled_StillDeduplicatesHandlerViaIdempotencyStore()
    {
        var handlerCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICommandHandler<TestCommand>>(new CountingCommandHandler(() => Interlocked.Increment(ref handlerCalls)));
        services.AddSingleton<IInboxStorage>(new AllowingDuplicateInboxStorage(TimeProvider.System));
        services.AddHeroMessaging()
            .WithMediator()
            .WithInbox()
            .WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var command = new TestCommand { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{command.MessageId}:handler:{typeof(CountingCommandHandler).FullName}";
        var options = new InboxOptions { RequireIdempotency = false };

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(await inbox.ProcessIncomingAsync(command, options, TestContext.Current.CancellationToken));
            await WaitUntilAsync(async () => await store.ExistsAsync(key, TestContext.Current.CancellationToken), TimeSpan.FromSeconds(10));

            Assert.True(await inbox.ProcessIncomingAsync(command, options, TestContext.Current.CancellationToken));
            await WaitUntilAsync(async () => await inbox.GetUnprocessedCountAsync(TestContext.Current.CancellationToken) == 0, TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref handlerCalls));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Inbox_WithCustomIdempotencyPolicy_ClassifiesCustomPermanentFailureWithoutRetrying()
    {
        var handlerCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ICommandHandler<TestCommand>>(new DelegateCommandHandler(_ =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.FromException(new CustomDomainRuleException("account frozen"));
        }));
        services.AddSingleton<IIdempotencyPolicy>(new CustomDomainRulePolicy());
        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithInbox()
            .WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IInboxStorage>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var command = new TestCommand { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{command.MessageId}:handler:{typeof(DelegateCommandHandler).FullName}";

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(await inbox.ProcessIncomingAsync(command, cancellationToken: TestContext.Current.CancellationToken));

            var entry = await WaitForInboxStatusAsync(storage, command.MessageId.ToString(), InboxStatus.Failed, TimeSpan.FromSeconds(10));
            Assert.Equal(InboxStatus.Failed, entry?.Status);
            Assert.Equal(1, Volatile.Read(ref handlerCalls));
            Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Inbox_WithTransactionsAndIdempotency_CommitFailureDropsDeferredSuccessAndRetrySucceeds()
    {
        var handlerCalls = 0;
        var executor = new RecordingTransactionExecutor
        {
            ShouldFailCommit = opName => opName.Contains("command TestCommand", StringComparison.Ordinal) && Volatile.Read(ref handlerCalls) == 1
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ITransactionExecutor>(executor);
        services.AddSingleton<IUnitOfWorkFactory, FakeUnitOfWorkFactory>();
        services.AddSingleton<ICommandHandler<TestCommand>>(new CountingCommandHandler(() => Interlocked.Increment(ref handlerCalls)));

        var builder = services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithOutbox()
            .WithInbox()
            .WithIdempotency();
        builder.WithTransactions(new TransactionConfiguration
        {
            CommandIsolationLevel = IsolationLevel.ReadCommitted,
            QueryIsolationLevel = null,
            EventIsolationLevel = null,
            OutboxIsolationLevel = null,
            InboxIsolationLevel = null
        });

        await using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IInboxStorage>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var command = new TestCommand { MessageId = Guid.NewGuid() };
        var key = $"idempotency:{command.MessageId}:handler:{typeof(CountingCommandHandler).FullName}";

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(await inbox.ProcessIncomingAsync(command, cancellationToken: TestContext.Current.CancellationToken));

            var entry = await WaitForInboxStatusAsync(storage, command.MessageId.ToString(), InboxStatus.Processed, TimeSpan.FromSeconds(10));
            Assert.Equal(InboxStatus.Processed, entry?.Status);
            Assert.Equal(2, Volatile.Read(ref handlerCalls));
            Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Inbox_ProcessIncomingFromTransactionalCommandHandler_DoesNotLeakAmbientCommitScopeToInboxWorker()
    {
        var eventProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventId = Guid.NewGuid();
        var eventKey = $"idempotency:{eventId}:handler:{typeof(DelegateEventHandler).FullName}";
        var executor = new RecordingTransactionExecutor
        {
            ShouldFailCommit = opName => opName.Contains("command TestCommand", StringComparison.Ordinal)
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ITransactionExecutor>(executor);
        services.AddSingleton<IUnitOfWorkFactory, FakeUnitOfWorkFactory>();
        services.AddSingleton<IEventHandler<TestEvent>>(new DelegateEventHandler(_ =>
        {
            eventProcessed.TrySetResult();
            return Task.CompletedTask;
        }));
        services.AddSingleton<ICommandHandler<TestCommand>>(sp =>
            new DelegateCommandHandler(async _ =>
            {
                var inbox = sp.GetRequiredService<IInboxProcessor>();
                var storage = sp.GetRequiredService<IInboxStorage>();
                await inbox.ProcessIncomingAsync(new TestEvent { MessageId = eventId }, cancellationToken: TestContext.Current.CancellationToken);
                // Wait for the Inbox worker to finish while the outer command's IdempotencyCommitScope is still active.
                await eventProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                var processed = await WaitForInboxStatusAsync(storage, eventId.ToString(), InboxStatus.Processed, TimeSpan.FromSeconds(5));
                Assert.Equal(InboxStatus.Processed, processed?.Status);
            }));

        var builder = services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithMediator()
            .WithEventBus()
            .WithOutbox()
            .WithInbox()
            .WithIdempotency();
        builder.WithTransactions(new TransactionConfiguration
        {
            CommandIsolationLevel = IsolationLevel.ReadCommitted,
            QueryIsolationLevel = null,
            EventIsolationLevel = null,
            OutboxIsolationLevel = null,
            InboxIsolationLevel = null
        });

        await using var provider = services.BuildServiceProvider();
        var commandProcessor = provider.GetRequiredService<ICommandProcessor>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var store = provider.GetRequiredService<IIdempotencyStore>();

        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Outer command fails commit and discards its own scope; the Inbox event's idempotency record must survive.
            await Assert.ThrowsAsync<IOException>(() =>
                commandProcessor.SendAsync(new TestCommand { MessageId = Guid.NewGuid() }, TestContext.Current.CancellationToken));

            Assert.True(await store.ExistsAsync(eventKey, TestContext.Current.CancellationToken));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    // --- Transport Consumers + Idempotency (14 tests) ---

    [Fact]
    public async Task TransportConsumer_WithIdempotency_AutoAckDuplicateQueueDelivery_RunsHandlerOnceAndStoresConsumerScopedKey()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(2, consumer.GetMetrics().MessagesAcknowledged);
        Assert.True(await store.ExistsAsync($"idempotency:{messageId}:consumer:Queue:orders", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_ManualAckDuplicateDelivery_SkipsHandlerAndAcknowledgesDuplicate()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("manual-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, async (_, ctx, ct) =>
        {
            Interlocked.Increment(ref calls);
            await ctx.AcknowledgeAsync(ct);
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(2, consumer.GetMetrics().MessagesAcknowledged);
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_DeferredOrRejectedDelivery_IsNotCachedAsSuccessAndRunsAgain()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("defer-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, async (_, ctx, ct) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            if (attempt == 1)
            {
                await ctx.DeferAsync(TimeSpan.FromMilliseconds(20), ct);
                return;
            }
            if (attempt == 2)
            {
                await ctx.RejectAsync(requeue: true, ct);
                return;
            }
            await ctx.AcknowledgeAsync(ct);
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:defer-orders";
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.True(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_ManualAckWithoutSettlement_DoesNotCacheSuccess()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("unsettled-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:unsettled-orders";
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesProcessed == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_IdempotentFailure_CachesFailureAndRetriesDoNotRerunHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("perm-fail-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException(new ArgumentException("bad payload"));
        }, new ConsumerOptions
        {
            AutoAcknowledge = true,
            MessageRetryPolicy = new RetryPolicy
            {
                MaxAttempts = 2,
                InitialDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(50),
                UseExponentialBackoff = false
            }
        }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:perm-fail-orders";
        await transport.SendAsync(queue, new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId), TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesDeadLettered == 1), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(3, consumer.GetMetrics().MessagesFailed);
        var cached = await store.GetAsync(key, TestContext.Current.CancellationToken);
        Assert.NotNull(cached);
        Assert.Equal(IdempotencyStatus.Failure, cached.Status);
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_TransientFailure_IsNotCachedAndRetrySucceeds()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("transient-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Task.FromException(new TimeoutException("network blip"));
            return Task.CompletedTask;
        }, new ConsumerOptions
        {
            AutoAcknowledge = true,
            MessageRetryPolicy = new RetryPolicy
            {
                MaxAttempts = 2,
                InitialDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(50),
                UseExponentialBackoff = false
            }
        }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:transient-orders";
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal(IdempotencyStatus.Success, (await store.GetAsync(key, TestContext.Current.CancellationToken))?.Status);

        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_CompetingQueueConsumers_ShareIdempotencyKeyAcrossInstances()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("competing-orders");
        var calls = 0;
        var messageId = Guid.NewGuid().ToString();
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);

        var consumerA = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumerA.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));
        await consumerA.DisposeAsync();

        var consumerB = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumerB.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_TopicSubscribers_IsolateKeysAcrossGroupsAndUnnamedSubscribers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var topic = TransportAddress.Topic("order-events");
        int groupA = 0, groupB = 0, unnamed1 = 0, unnamed2 = 0;

        var cGroupA = await transport.SubscribeAsync(topic, (_, _, _) => { Interlocked.Increment(ref groupA); return Task.CompletedTask; },
            new ConsumerOptions { ConsumerGroup = "billing", AutoAcknowledge = true }, TestContext.Current.CancellationToken);
        var cGroupB = await transport.SubscribeAsync(topic, (_, _, _) => { Interlocked.Increment(ref groupB); return Task.CompletedTask; },
            new ConsumerOptions { ConsumerGroup = "shipping", AutoAcknowledge = true }, TestContext.Current.CancellationToken);
        var cUnnamed1 = await transport.SubscribeAsync(topic, (_, _, _) => { Interlocked.Increment(ref unnamed1); return Task.CompletedTask; },
            new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);
        var cUnnamed2 = await transport.SubscribeAsync(topic, (_, _, _) => { Interlocked.Increment(ref unnamed2); return Task.CompletedTask; },
            new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        await transport.PublishAsync(topic, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(
            cGroupA.GetMetrics().MessagesAcknowledged == 1 &&
            cGroupB.GetMetrics().MessagesAcknowledged == 1 &&
            cUnnamed1.GetMetrics().MessagesAcknowledged == 1 &&
            cUnnamed2.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));

        await transport.PublishAsync(topic, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(
            cGroupA.GetMetrics().MessagesAcknowledged == 2 &&
            cGroupB.GetMetrics().MessagesAcknowledged == 2 &&
            cUnnamed1.GetMetrics().MessagesAcknowledged == 2 &&
            cUnnamed2.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref groupA));
        Assert.Equal(1, Volatile.Read(ref groupB));
        Assert.Equal(1, Volatile.Read(ref unnamed1));
        Assert.Equal(1, Volatile.Read(ref unnamed2));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_NonGuidAndBlankMessageIds_HandledSafely()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("string-ids");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        var nonGuidEnvelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, "ext-order-42");
        await transport.SendAsync(queue, nonGuidEnvelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, nonGuidEnvelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.True(await store.ExistsAsync("idempotency:ext-order-42:consumer:Queue:string-ids", TestContext.Current.CancellationToken));

        var blankEnvelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, string.Empty);
        await transport.SendAsync(queue, blankEnvelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, blankEnvelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 4), TimeSpan.FromSeconds(5));

        Assert.Equal(3, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_StoreOutage_ProcessesMessageWithoutCrashing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IIdempotencyStore>(new OutageIdempotencyStore());
        services.AddInMemoryTransport();
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);

        var queue = TransportAddress.Queue("outage-orders");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        await transport.SendAsync(queue, new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString()),
            TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 1), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(1, consumer.GetMetrics().MessagesAcknowledged);
    }

    [Fact]
    public async Task TransportConsumer_AddInMemoryTransportAfterWithIdempotency_WrapsOnceWithoutDoubleDecoration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHeroMessaging().WithIdempotency();
        services.AddInMemoryTransport();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        Assert.Equal("IdempotentMessageTransportDecorator", transport.GetType().Name);

        await transport.ConnectAsync(TestContext.Current.CancellationToken);
        var queue = TransportAddress.Queue("late-transport");
        var calls = 0;
        var consumer = await transport.SubscribeAsync(queue, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TransportConsumer_DecoratingConfirmedTransport_PreservesConfirmedQueueAndPublishCapabilities()
    {
        var fake = new FakeConfirmedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(fake);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();

        var queueTransport = Assert.IsAssignableFrom<IConfirmedQueueTransport>(transport);
        var publishTransport = Assert.IsAssignableFrom<IConfirmedPublishTransport>(transport);

        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        await queueTransport.SendConfirmedAsync(TransportAddress.Queue("q"), envelope, TestContext.Current.CancellationToken);
        await publishTransport.PublishConfirmedAsync(TransportAddress.Topic("t"), envelope, TestContext.Current.CancellationToken);
        Assert.Equal(1, fake.SendConfirmedCalls);
        Assert.Equal(1, fake.PublishConfirmedCalls);

        var handlerCalls = 0;
        await transport.SubscribeAsync(TransportAddress.Queue("q"), (_, _, _) =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.CompletedTask;
        }, new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        await fake.DeliverAsync(envelope, TestContext.Current.CancellationToken);
        await fake.DeliverAsync(envelope, TestContext.Current.CancellationToken);

        Assert.Equal(1, handlerCalls);
    }

    [Fact]
    public async Task InboxTransportSubscription_WithIdempotency_BypassesTransportLayerCacheSoInboxMetricsTrackDuplicatesAndHandlersStillDeduplicate()
    {
        var handlerCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IEventHandler<TestEvent>>(new DelegateEventHandler(_ =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.CompletedTask;
        }));
        services.AddInMemoryTransport();
        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithEventBus()
            .WithInbox()
            .WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var storage = provider.GetRequiredService<IInboxStorage>();
        var serializer = new SystemTextJsonTestSerializer();
        await transport.ConnectAsync(TestContext.Current.CancellationToken);
        await inbox.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var queue = TransportAddress.Queue("inbox-sub");
            var consumer = await InboxTransportSubscription.SubscribeAsync<TestEvent>(
                transport, queue, inbox, serializer, cancellationToken: TestContext.Current.CancellationToken);

            var @event = new TestEvent { MessageId = Guid.NewGuid() };
            var payload = await serializer.SerializeAsync(@event, TestContext.Current.CancellationToken);
            var envelope = new TransportEnvelope(nameof(TestEvent), payload, @event.MessageId.ToString())
            {
                ContentType = serializer.ContentType
            };

            await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);
            await transport.SendAsync(queue, envelope, TestContext.Current.CancellationToken);

            await WaitUntilAsync(() => Task.FromResult(consumer.GetMetrics().MessagesAcknowledged == 2), TimeSpan.FromSeconds(5));
            var entry = await WaitForInboxStatusAsync(storage, @event.MessageId.ToString(), InboxStatus.Processed, TimeSpan.FromSeconds(10));

            Assert.Equal(InboxStatus.Processed, entry?.Status);
            Assert.Equal(1, inbox.GetMetrics().DuplicateMessages);
            Assert.Equal(1, Volatile.Read(ref handlerCalls));
        }
        finally
        {
            await inbox.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_AcknowledgeThrowsInvalidOperationException_DoesNotCacheFailure()
    {
        var fake = new FakeConfirmedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(fake);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();

        var attempts = 0;
        var handlerCalls = 0;
        fake.AcknowledgeHook = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("channel closed before ack");
            return Task.CompletedTask;
        };

        await transport.SubscribeAsync(TransportAddress.Queue("ack-fail"), async (_, ctx, ct) =>
        {
            Interlocked.Increment(ref handlerCalls);
            await ctx.AcknowledgeAsync(ct);
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:ack-fail";
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.DeliverAsync(envelope, TestContext.Current.CancellationToken));
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        await fake.DeliverAsync(envelope, TestContext.Current.CancellationToken);
        Assert.Equal(2, Volatile.Read(ref handlerCalls));
        Assert.Equal(IdempotencyStatus.Success, (await store.GetAsync(key, TestContext.Current.CancellationToken))?.Status);
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_ManualAckCachedFailure_RethrowsWithoutAcknowledging()
    {
        var fake = new FakeConfirmedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(fake);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();

        var ackCalls = 0;
        var handlerCalls = 0;
        fake.AcknowledgeHook = () =>
        {
            Interlocked.Increment(ref ackCalls);
            return Task.CompletedTask;
        };

        await transport.SubscribeAsync(TransportAddress.Queue("manual-cached-fail"), (_, _, _) =>
        {
            Interlocked.Increment(ref handlerCalls);
            return Task.FromException(new ArgumentException("invalid payload"));
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => fake.DeliverAsync(envelope, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => fake.DeliverAsync(envelope, TestContext.Current.CancellationToken));

        Assert.Equal(1, Volatile.Read(ref handlerCalls));
        Assert.Equal(0, Volatile.Read(ref ackCalls));
    }

    [Fact]
    public async Task TransportConsumer_WithIdempotency_HandlerThrowsInvalidOperationAfterAck_DoesNotCacheFailure()
    {
        var fake = new FakeConfirmedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(fake);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var store = provider.GetRequiredService<IIdempotencyStore>();

        var handlerCalls = 0;
        await transport.SubscribeAsync(TransportAddress.Queue("post-ack-throw"), async (_, ctx, ct) =>
        {
            var attempt = Interlocked.Increment(ref handlerCalls);
            await ctx.AcknowledgeAsync(ct);
            if (attempt == 1)
                throw new InvalidOperationException("post-ack logging failure");
        }, new ConsumerOptions { AutoAcknowledge = false }, TestContext.Current.CancellationToken);

        var messageId = Guid.NewGuid().ToString();
        var key = $"idempotency:{messageId}:consumer:Queue:post-ack-throw";
        var envelope = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, messageId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.DeliverAsync(envelope, TestContext.Current.CancellationToken));
        Assert.False(await store.ExistsAsync(key, TestContext.Current.CancellationToken));

        await fake.DeliverAsync(envelope, TestContext.Current.CancellationToken);
        Assert.Equal(2, Volatile.Read(ref handlerCalls));
        Assert.Equal(IdempotencyStatus.Success, (await store.GetAsync(key, TestContext.Current.CancellationToken))?.Status);
    }

    [Fact]
    public async Task InboxTransportSubscription_WithIdempotency_PreservesCallerPropertiesWithoutMutatingInput()
    {
        var fake = new FakeConfirmedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(fake);
        services.AddHeroMessaging()
            .UseInMemoryStorage()
            .WithInbox()
            .WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<IMessageTransport>();
        var inbox = provider.GetRequiredService<IInboxProcessor>();
        var callerProperties = new Dictionary<string, object> { ["tenant"] = "acme" };
        var consumerOptions = new ConsumerOptions { Properties = callerProperties };

        await InboxTransportSubscription.SubscribeAsync<TestEvent>(
            transport,
            TransportAddress.Queue("prop-preserve"),
            inbox,
            new SystemTextJsonTestSerializer(),
            consumerOptions: consumerOptions,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(callerProperties);
        Assert.False(callerProperties.ContainsKey(IdempotentMessageTransportDecorator.BypassPropertyKey));
        Assert.NotNull(fake.LastSubscribeOptions?.Properties);
        Assert.Equal("acme", fake.LastSubscribeOptions.Properties["tenant"]);
        Assert.Equal(true, fake.LastSubscribeOptions.Properties[IdempotentMessageTransportDecorator.BypassPropertyKey]);
    }

    [Fact]
    public async Task TransportConsumer_MultipleTransportsBeforeWithIdempotency_WrapsAllInPlacePreservingOverrideOrder()
    {
        var first = new FakeConfirmedTransport("First");
        var second = new FakeConfirmedTransport("Second");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IMessageTransport>(first);
        services.AddSingleton<IMessageTransport>(second);
        services.AddHeroMessaging().WithIdempotency();

        await using var provider = services.BuildServiceProvider();
        var defaultTransport = provider.GetRequiredService<IMessageTransport>();
        var allTransports = provider.GetServices<IMessageTransport>().ToArray();

        Assert.Equal("Second", defaultTransport.Name);
        Assert.Equal(2, allTransports.Length);
        Assert.Equal(["First", "Second"], [.. allTransports.Select(t => t.Name)]);

        int firstCalls = 0, secondCalls = 0;
        await allTransports[0].SubscribeAsync(TransportAddress.Queue("q1"), (_, _, _) => { Interlocked.Increment(ref firstCalls); return Task.CompletedTask; },
            new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);
        await allTransports[1].SubscribeAsync(TransportAddress.Queue("q2"), (_, _, _) => { Interlocked.Increment(ref secondCalls); return Task.CompletedTask; },
            new ConsumerOptions { AutoAcknowledge = true }, TestContext.Current.CancellationToken);

        var env1 = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        var env2 = new TransportEnvelope("OrderCreated", ReadOnlyMemory<byte>.Empty, Guid.NewGuid().ToString());
        await first.DeliverAsync(env1, TestContext.Current.CancellationToken);
        await first.DeliverAsync(env1, TestContext.Current.CancellationToken);
        await second.DeliverAsync(env2, TestContext.Current.CancellationToken);
        await second.DeliverAsync(env2, TestContext.Current.CancellationToken);

        Assert.Equal(1, firstCalls);
        Assert.Equal(1, secondCalls);
    }

    // --- Test doubles & helpers ---

    public sealed record TestCommand : ICommand
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    public sealed record TestEvent : IEvent
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class CustomDomainRuleException(string message) : Exception(message);

    private sealed class CustomDomainRulePolicy : IIdempotencyPolicy
    {
        public TimeSpan SuccessTtl => TimeSpan.FromHours(24);
        public TimeSpan FailureTtl => TimeSpan.FromHours(1);
        public bool CacheFailures => true;
        public IIdempotencyKeyGenerator KeyGenerator { get; } = new MessageIdKeyGenerator();
        public bool IsIdempotentFailure(Exception exception) => exception is CustomDomainRuleException;
    }

    private sealed class CountingCommandHandler(Action onHandle) : ICommandHandler<TestCommand>
    {
        public Task HandleAsync(TestCommand command, CancellationToken cancellationToken = default)
        {
            onHandle();
            return Task.CompletedTask;
        }
    }

    private sealed class DelegateCommandHandler(Func<TestCommand, Task> onHandle) : ICommandHandler<TestCommand>
    {
        public Task HandleAsync(TestCommand command, CancellationToken cancellationToken = default) => onHandle(command);
    }

    private sealed class DelegateEventHandler(Func<TestEvent, Task> onHandle) : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event, CancellationToken cancellationToken = default) => onHandle(@event);
    }

    private sealed class FirstFanOutEventHandler(Action onHandle) : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event, CancellationToken cancellationToken = default)
        {
            onHandle();
            return Task.CompletedTask;
        }
    }

    private sealed class SecondFanOutEventHandler(Func<Task> onHandle) : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event, CancellationToken cancellationToken = default) => onHandle();
    }

    private sealed class FailFirstMarkProcessedInboxStorage(IInboxStorage inner, int failCount) : IInboxStorage
    {
        private int _remaining = failCount;

        public Task<InboxEntry?> AddAsync(IMessage message, InboxOptions options, CancellationToken cancellationToken = default)
            => inner.AddAsync(message, options, cancellationToken);

        public Task<bool> IsDuplicateAsync(string messageId, TimeSpan? window = null, CancellationToken cancellationToken = default)
            => inner.IsDuplicateAsync(messageId, window, cancellationToken);

        public Task<InboxEntry?> GetAsync(string messageId, CancellationToken cancellationToken = default)
            => inner.GetAsync(messageId, cancellationToken);

        public Task<bool> MarkProcessedAsync(string messageId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _remaining) >= 0)
                throw new IOException("transient failure updating inbox status");
            return inner.MarkProcessedAsync(messageId, cancellationToken);
        }

        public Task<bool> MarkFailedAsync(string messageId, string error, CancellationToken cancellationToken = default)
            => inner.MarkFailedAsync(messageId, error, cancellationToken);

        public Task<IEnumerable<InboxEntry>> GetPendingAsync(InboxQuery query, CancellationToken cancellationToken = default)
            => inner.GetPendingAsync(query, cancellationToken);

        public Task<IEnumerable<InboxEntry>> GetUnprocessedAsync(int limit = 100, CancellationToken cancellationToken = default)
            => inner.GetUnprocessedAsync(limit, cancellationToken);

        public Task<long> GetUnprocessedCountAsync(CancellationToken cancellationToken = default)
            => inner.GetUnprocessedCountAsync(cancellationToken);

        public Task CleanupOldEntriesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
            => inner.CleanupOldEntriesAsync(olderThan, cancellationToken);
    }

    private sealed class AllowingDuplicateInboxStorage(TimeProvider timeProvider) : IInboxStorage
    {
        private readonly ConcurrentDictionary<string, InboxEntry> _entries = new();

        public Task<InboxEntry?> AddAsync(IMessage message, InboxOptions options, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid().ToString("N");
            var entry = new InboxEntry { Id = id, Message = message, Options = options, ReceivedAt = timeProvider.GetUtcNow() };
            _entries[id] = entry;
            return Task.FromResult<InboxEntry?>(entry);
        }

        public Task<bool> IsDuplicateAsync(string messageId, TimeSpan? window = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<InboxEntry?> GetAsync(string messageId, CancellationToken cancellationToken = default)
            => Task.FromResult(_entries.TryGetValue(messageId, out var entry) ? entry : null);

        public Task<bool> MarkProcessedAsync(string messageId, CancellationToken cancellationToken = default)
        {
            if (!_entries.TryGetValue(messageId, out var entry))
                return Task.FromResult(false);
            entry.Status = InboxStatus.Processed;
            entry.ProcessedAt = timeProvider.GetUtcNow();
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(string messageId, string error, CancellationToken cancellationToken = default)
        {
            if (!_entries.TryGetValue(messageId, out var entry))
                return Task.FromResult(false);
            entry.Status = InboxStatus.Failed;
            entry.Error = error;
            return Task.FromResult(true);
        }

        public Task<IEnumerable<InboxEntry>> GetPendingAsync(InboxQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<InboxEntry>>([.. _entries.Values.Where(e => e.Status == InboxStatus.Pending)]);

        public Task<IEnumerable<InboxEntry>> GetUnprocessedAsync(int limit = 100, CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<InboxEntry>>([.. _entries.Values.Where(e => e.Status == InboxStatus.Pending).Take(limit)]);

        public Task<long> GetUnprocessedCountAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((long)_entries.Values.Count(e => e.Status == InboxStatus.Pending));

        public Task CleanupOldEntriesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class OutageIdempotencyStore : IIdempotencyStore
    {
        public ValueTask<IdempotencyResponse?> GetAsync(string idempotencyKey, CancellationToken cancellationToken = default)
            => throw new IOException("store read unavailable");

        public ValueTask StoreSuccessAsync(string idempotencyKey, object? result, TimeSpan ttl, CancellationToken cancellationToken = default)
            => throw new IOException("store write unavailable");

        public ValueTask StoreFailureAsync(string idempotencyKey, Exception exception, TimeSpan ttl, CancellationToken cancellationToken = default)
            => throw new IOException("store write unavailable");

        public ValueTask<bool> ExistsAsync(string idempotencyKey, CancellationToken cancellationToken = default)
            => throw new IOException("store exists unavailable");

        public ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0);
    }

    private sealed class FakeConfirmedTransport(string name = "FakeConfirmed") : IConfirmedQueueTransport, IConfirmedPublishTransport
    {
        private Func<TransportEnvelope, MessageContext, CancellationToken, Task>? _handler;
        private TransportAddress _source;
        private int _sendConfirmedCalls;
        private int _publishConfirmedCalls;

        public int SendConfirmedCalls => Volatile.Read(ref _sendConfirmedCalls);
        public int PublishConfirmedCalls => Volatile.Read(ref _publishConfirmedCalls);
        public Func<Task>? AcknowledgeHook { get; set; }
        public ConsumerOptions? LastSubscribeOptions { get; private set; }

        public string Name => name;
        public TransportState State => TransportState.Connected;
        public event EventHandler<TransportStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler<TransportErrorEventArgs>? Error { add { } remove { } }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendConfirmedAsync(TransportAddress destination, TransportEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendConfirmedCalls);
            return Task.CompletedTask;
        }

        public Task PublishConfirmedAsync(TransportAddress topic, TransportEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _publishConfirmedCalls);
            return Task.CompletedTask;
        }

        public Task<ITransportConsumer> SubscribeAsync(
            TransportAddress source,
            Func<TransportEnvelope, MessageContext, CancellationToken, Task> handler,
            ConsumerOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _source = source;
            _handler = handler;
            LastSubscribeOptions = options;
            return Task.FromResult<ITransportConsumer>(new FakeConsumer(source));
        }

        public async Task DeliverAsync(TransportEnvelope envelope, CancellationToken cancellationToken = default)
        {
            var ctx = new MessageContext(Name, _source)
            {
                Acknowledge = _ => AcknowledgeHook?.Invoke() ?? Task.CompletedTask
            };
            await _handler!(envelope, ctx, cancellationToken).ConfigureAwait(false);
        }

        public Task ConfigureTopologyAsync(TransportTopology topology, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<TransportHealth> GetHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TransportHealth { TransportName = Name });
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class FakeConsumer(TransportAddress source) : ITransportConsumer
        {
            public string ConsumerId => "fake";
            public TransportAddress Source => source;
            public bool IsActive => true;
            public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ConsumerMetrics GetMetrics() => new();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingTransactionExecutor : ITransactionExecutor
    {
        public Func<string, bool>? ShouldFailCommit { get; init; }

        public Task ExecuteInTransactionAsync(
            Func<CancellationToken, Task> operation,
            string operationName,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default)
            => ExecuteInTransactionAsync<object?>(async ct =>
            {
                await operation(ct).ConfigureAwait(false);
                return null;
            }, operationName, isolationLevel, cancellationToken);

        public async Task<TResult> ExecuteInTransactionAsync<TResult>(
            Func<CancellationToken, Task<TResult>> operation,
            string operationName,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default)
        {
            var result = await operation(cancellationToken).ConfigureAwait(false);
            if (ShouldFailCommit?.Invoke(operationName) ?? false)
                throw new IOException($"commit failed for {operationName}");
            return result;
        }
    }

    private sealed class FakeUnitOfWorkFactory : IUnitOfWorkFactory
    {
        public Task<IUnitOfWork> CreateAsync(CancellationToken cancellationToken = default)
            => CreateAsync(IsolationLevel.ReadCommitted, cancellationToken);

        public Task<IUnitOfWork> CreateAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class SystemTextJsonTestSerializer : IMessageSerializer
    {
        public string ContentType => "application/json";

        public ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(JsonSerializer.SerializeToUtf8Bytes(message));

        public int Serialize<T>(T message, Span<byte> destination)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            bytes.CopyTo(destination);
            return bytes.Length;
        }

        public bool TrySerialize<T>(T message, Span<byte> destination, out int bytesWritten)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            if (bytes.Length > destination.Length)
            {
                bytesWritten = 0;
                return false;
            }
            bytes.CopyTo(destination);
            bytesWritten = bytes.Length;
            return true;
        }

        public int GetRequiredBufferSize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message).Length;

        public ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class
            => ValueTask.FromResult(JsonSerializer.Deserialize<T>(data)!);

        public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class
            => JsonSerializer.Deserialize<T>(data)!;

        public ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(JsonSerializer.Deserialize(data, messageType));

        public object? Deserialize(ReadOnlySpan<byte> data, Type messageType)
            => JsonSerializer.Deserialize(data, messageType);
    }

    private static async Task<InboxEntry?> WaitForInboxStatusAsync(IInboxStorage storage, string id, InboxStatus expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        InboxEntry? entry;
        do
        {
            entry = await storage.GetAsync(id, TestContext.Current.CancellationToken);
            if (entry?.Status == expected)
                return entry;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        while (DateTime.UtcNow < deadline);
        return entry;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition().ConfigureAwait(false))
                return;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException($"Condition was not met within {timeout}.");
    }
}
