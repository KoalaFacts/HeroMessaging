using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Processing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HeroMessaging.Tests.Unit.Processing;

[Trait("Category", "Unit")]
public sealed class ExternalOutboxSerializerInvokerTests
{
    private sealed record FirstMessage : IMessage
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed record SecondMessage : IMessage
    {
        public Guid MessageId { get; init; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; init; }
        public string? CausationId { get; init; }
        public Dictionary<string, object>? Metadata { get; init; }
    }

    private sealed class RecordingSerializer : IMessageSerializer
    {
        public List<Type> ObservedTypeArguments { get; } = [];
        public string ContentType => "application/test";

        public ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
        {
            ObservedTypeArguments.Add(typeof(T));
            return new ValueTask<byte[]>([1]);
        }

        public int Serialize<T>(T message, Span<byte> destination) => throw new NotSupportedException();
        public bool TrySerialize<T>(T message, Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
        public int GetRequiredBufferSize<T>(T message) => throw new NotSupportedException();
        public ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class => throw new NotSupportedException();
        public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class => throw new NotSupportedException();
        public ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? Deserialize(ReadOnlySpan<byte> data, Type messageType) => throw new NotSupportedException();
    }

    [Fact]
    public async Task InvokerCache_DispatchesDistinctConcreteTypesWithoutDlrAndCachesDelegates()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new RecordingSerializer();
        IMessage first = new FirstMessage();
        IMessage second = new SecondMessage();

        var firstInvoker = ExternalOutboxSerializerInvokerCache.Get(first.GetType());
        var firstInvokerAgain = ExternalOutboxSerializerInvokerCache.Get(typeof(FirstMessage));
        var secondInvoker = ExternalOutboxSerializerInvokerCache.Get(second.GetType());

        Assert.Same(firstInvoker, firstInvokerAgain);
        Assert.NotSame(firstInvoker, secondInvoker);

        await firstInvoker(serializer, first, ct);
        await secondInvoker(serializer, second, ct);

        Assert.Equal([typeof(FirstMessage), typeof(SecondMessage)], serializer.ObservedTypeArguments);
    }

    [Fact]
    public async Task ExternalOutboxDelivery_PrefersRegisteredSerializationDispatcher()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new RecordingSerializer();
        var dispatcherCalled = false;
        var dispatcher = new StubDispatcher((ser, msg, token) =>
        {
            dispatcherCalled = true;
            if (msg is FirstMessage typed)
            {
                return (true, ser.SerializeAsync(typed, token));
            }

            return (false, default);
        });

        var delivery = new ExternalOutboxDelivery(
            Mock.Of<IExternalOutboxStorage>(),
            Mock.Of<IConfirmedQueueTransport>(),
            serializer,
            TimeProvider.System,
            NullLogger.Instance,
            dispatcher,
            ExternalOutboxSerializerInvokerCache.Get);

        var bytes = await delivery.SerializeConcreteAsync(new FirstMessage(), ct);

        Assert.True(dispatcherCalled);
        Assert.Equal([1], bytes);
        Assert.Equal([typeof(FirstMessage)], serializer.ObservedTypeArguments);
    }

    [Fact]
    public async Task ExternalOutboxDelivery_FallsBackWhenDispatcherReturnsFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new RecordingSerializer();
        var dispatcherCalled = false;
        var dispatcher = new StubDispatcher((_, _, _) =>
        {
            dispatcherCalled = true;
            return (false, default);
        });

        var delivery = new ExternalOutboxDelivery(
            Mock.Of<IExternalOutboxStorage>(),
            Mock.Of<IConfirmedQueueTransport>(),
            serializer,
            TimeProvider.System,
            NullLogger.Instance,
            dispatcher,
            ExternalOutboxSerializerInvokerCache.Get);

        var bytes = await delivery.SerializeConcreteAsync(new SecondMessage(), ct);

        Assert.True(dispatcherCalled);
        Assert.Equal([1], bytes);
        Assert.Equal([typeof(SecondMessage)], serializer.ObservedTypeArguments);
    }

    private sealed class StubDispatcher(
        Func<IMessageSerializer, IMessage, CancellationToken, (bool Handled, ValueTask<byte[]> Result)> handler)
        : IMessageSerializationDispatcher
    {
        public bool TrySerializeAsync(
            IMessageSerializer serializer,
            IMessage message,
            CancellationToken cancellationToken,
            out ValueTask<byte[]> result)
        {
            var (handled, serializedResult) = handler(serializer, message, cancellationToken);
            result = serializedResult;
            return handled;
        }
    }
}
