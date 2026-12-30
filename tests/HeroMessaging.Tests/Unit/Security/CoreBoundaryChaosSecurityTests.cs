using System.Buffers;
using System.IO.Compression;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Idempotency;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Idempotency.Decorators;
using HeroMessaging.Internal;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HeroMessaging.Tests.Unit.Security;

/// <summary>
/// Deterministic seeded chaos/adversarial security tests covering core trust boundaries:
/// idempotency exception reconstruction, type resolution, buffer pooling, GZip decompression,
/// outbox address validation, and transport address parsing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class CoreBoundaryChaosSecurityTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    private sealed class ChaosTestMessage : IMessage
    {
        public Guid MessageId { get; set; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
    }

    private sealed class TrackingArrayPool : ArrayPool<byte>
    {
        public List<byte[]> ReturnedArrays { get; } = [];
        public List<bool> ClearFlags { get; } = [];

        public override byte[] Rent(int minimumLength) => new byte[minimumLength];

        public override void Return(byte[] array, bool clearArray = false)
        {
            ReturnedArrays.Add(array);
            ClearFlags.Add(clearArray);
        }
    }

    [Fact]
    public async Task IdempotencyDecorator_HostileFailureTypeInjection_AlwaysWrapsInSafeException()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new Mock<IMessageProcessor>();
        var store = new Mock<IIdempotencyStore>();
        var policy = new Mock<IIdempotencyPolicy>();
        var keyGen = new Mock<IIdempotencyKeyGenerator>();

        keyGen.Setup(k => k.GenerateKey(It.IsAny<IMessage>(), It.IsAny<ProcessingContext>())).Returns("chaos-key");
        policy.Setup(p => p.KeyGenerator).Returns(keyGen.Object);
        policy.Setup(p => p.SuccessTtl).Returns(TimeSpan.FromMinutes(5));
        policy.Setup(p => p.FailureTtl).Returns(TimeSpan.FromMinutes(5));

        var decorator = new IdempotencyDecorator(
            inner.Object,
            store.Object,
            policy.Object,
            NullLogger<IdempotencyDecorator>.Instance,
            new FakeTimeProvider());

        string[] hostileTypes =
        [
            "System.Diagnostics.Process, System.Diagnostics.Process",
            "System.IO.File, System.IO.FileSystem",
            "System.Windows.Data.ObjectDataProvider, PresentationFramework",
            "System.StackOverflowException",
            "System.OutOfMemoryException",
            "System.ArgumentException, mscorlib",
            "System.InvalidOperationException\0",
            "../../evil/Gadget",
            new string('X', 10240)
        ];

        foreach (var hostileType in hostileTypes)
        {
            store.Setup(s => s.GetAsync("chaos-key", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IdempotencyResponse
                {
                    IdempotencyKey = "chaos-key",
                    Status = IdempotencyStatus.Failure,
                    FailureType = hostileType,
                    FailureMessage = "simulated failure",
                    StoredAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
                });

            var result = await decorator.ProcessAsync(new ChaosTestMessage(), new ProcessingContext("chaos"), ct);
            Assert.False(result.Success);
            Assert.NotNull(result.Exception);
            Assert.Equal(typeof(Exception), result.Exception.GetType());
            Assert.Contains(hostileType, result.Exception.Message);
        }

        // Verify an allowlisted type still reconstructs cleanly.
        store.Setup(s => s.GetAsync("chaos-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IdempotencyResponse
            {
                IdempotencyKey = "chaos-key",
                Status = IdempotencyStatus.Failure,
                FailureType = typeof(InvalidOperationException).FullName,
                FailureMessage = "allowlisted",
                StoredAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            });

        var allowlisted = await decorator.ProcessAsync(new ChaosTestMessage(), new ProcessingContext("chaos"), ct);
        Assert.IsType<InvalidOperationException>(allowlisted.Exception);
        inner.Verify(i => i.ProcessAsync(It.IsAny<IMessage>(), It.IsAny<ProcessingContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RegisteredMessageTypeResolver_UntrustedChaosNames_AlwaysReturnNull()
    {
        var rng = new Random(ChaosSeed + 40);
        var resolver = new RegisteredMessageTypeResolver();
        resolver.Register<ChaosTestMessage>("chaos.v1");

        string[] hostileNames =
        [
            "",
            "   ",
            "System.String",
            "System.Diagnostics.Process",
            "System.Diagnostics.Process, System.Diagnostics.Process",
            "System.Windows.Data.ObjectDataProvider",
            "System.IO.FileInfo",
            "System.Object",
            "HeroMessaging.Tests.Unit.Security.CoreBoundaryChaosSecurityTests+ChaosTestMessage\0",
            "../ChaosTestMessage",
            new string('A', 8192)
        ];

        foreach (var name in hostileNames)
        {
            Assert.Null(resolver.Resolve(name));
        }

        var buffer = new char[64];
        for (var i = 0; i < 200; i++)
        {
            var len = rng.Next(1, buffer.Length + 1);
            for (var c = 0; c < len; c++)
            {
                buffer[c] = (char)rng.Next(0, 128);
            }

            Assert.Null(resolver.Resolve(new string(buffer, 0, len)));
        }

        Assert.Equal(typeof(ChaosTestMessage), resolver.Resolve("chaos.v1"));
    }

    [Fact]
    public void PooledByteBufferWriter_HostileSizeHintsOverflowAndScrubbing_AreSafe()
    {
        var trackingPool = new TrackingArrayPool();
        using (var writer = new PooledByteBufferWriter(trackingPool, initialCapacity: 16))
        {
            var secret = "SUPER-SECRET-TOKEN"u8;
            var span = writer.GetSpan(secret.Length);
            secret.CopyTo(span);
            writer.Advance(secret.Length);

            Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetSpan(int.MinValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetSpan(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetMemory(int.MinValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetMemory(-1));

            // Integer overflow regression guard: WrittenCount + int.MaxValue must throw OutOfMemoryException, not wrap negative.
            Assert.Throws<OutOfMemoryException>(() => writer.GetSpan(int.MaxValue));
            Assert.Throws<OutOfMemoryException>(() => writer.GetMemory(int.MaxValue));
            Assert.Throws<OutOfMemoryException>(() => writer.GetSpan(0x7FFFFFC7));

            // Advance bounds.
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(-1));
            Assert.Throws<InvalidOperationException>(() => writer.Advance(int.MaxValue));
        }

        Assert.NotEmpty(trackingPool.ReturnedArrays);
        Assert.All(trackingPool.ClearFlags, Assert.True);

        // Verify post-dispose operations fail closed with ObjectDisposedException.
        var disposed = new PooledByteBufferWriter(16);
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => disposed.GetSpan(4));
        Assert.Throws<ObjectDisposedException>(() => disposed.GetMemory(4));
        Assert.Throws<ObjectDisposedException>(() => disposed.Advance(1));
    }

    [Fact]
    public async Task GZipCompressionProvider_ChaosTruncationsFlipsAndOversizedSpan_AreBounded()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 41);
        var provider = new GZipCompressionProvider(maxDecompressedSize: 4096);

        var payload = new byte[512];
        rng.NextBytes(payload);
        var compressed = await provider.CompressAsync(payload, HeroMessaging.Abstractions.Configuration.CompressionLevel.Optimal, ct);

        // Truncate valid GZip at every offset.
        for (var len = 1; len < compressed.Length; len++)
        {
            var truncated = compressed[..len];
            try
            {
                await provider.DecompressAsync(truncated, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or InvalidOperationException) { }
        }

        // Flip every byte of valid GZip.
        for (var i = 0; i < compressed.Length; i++)
        {
            var flipped = (byte[])compressed.Clone();
            flipped[i] ^= 0xFF;
            try
            {
                await provider.DecompressAsync(flipped, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or InvalidOperationException) { }
        }

        // 200 seeded random byte arrays.
        for (var i = 0; i < 200; i++)
        {
            var garbage = new byte[rng.Next(1, 256)];
            rng.NextBytes(garbage);
            try
            {
                await provider.DecompressAsync(garbage, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or InvalidOperationException) { }
        }

        // Exact-limit + 1 decompression bomb against Span Decompress with huge destination buffer.
        var bombRaw = new byte[1024 * 1024];
        using var bombStream = new MemoryStream();
        using (var gz = new GZipStream(bombStream, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(bombRaw, 0, bombRaw.Length);
        }

        var bomb = bombStream.ToArray();
        var hugeDestination = new byte[8192];
        var exactDestination = new byte[4096];

        Assert.Throws<InvalidOperationException>(() => provider.Decompress(bomb.AsSpan(), hugeDestination));
        Assert.Throws<InvalidOperationException>(() => provider.Decompress(bomb.AsSpan(), exactDestination));
        Assert.False(provider.TryDecompress(bomb.AsSpan(), hugeDestination, out var written));
        Assert.Equal(0, written);
        Assert.False(provider.TryDecompress(bomb.AsSpan(), exactDestination, out written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void OutboxAndTransportAddress_ChaosInputs_FailPredictablyWithoutCrashing()
    {
        Assert.Throws<ArgumentException>(() => OutboxAddressValidator.Validate(new OutboxOptions
        {
            Destination = "orders",
            Topic = "order-events"
        }));
        Assert.Throws<ArgumentException>(() => OutboxAddressValidator.Validate(new OutboxOptions
        {
            RoutingKey = "orders.created"
        }));
        Assert.Throws<ArgumentException>(() => OutboxAddressValidator.Validate(new OutboxOptions
        {
            Destination = "   "
        }));
        Assert.Throws<ArgumentException>(() => OutboxAddressValidator.Validate(new OutboxOptions
        {
            Topic = "\t\r\n"
        }));

        Assert.Throws<ArgumentException>(() => TransportAddress.Parse(""));
        Assert.Throws<ArgumentException>(() => TransportAddress.Parse("   \r\n"));

        string[] chaosAddresses =
        [
            "rabbitmq://localhost:5672/queues/orders",
            "amqp://user@host:5672/topics/events",
            "hero://host/../../etc/passwd",
            "queue\r\nInjected-Header: evil",
            "queue\0nullbyte",
            new string('q', 8192)
        ];

        foreach (var raw in chaosAddresses)
        {
            var parsed = TransportAddress.Parse(raw);
            Assert.NotNull(parsed.Name);
        }
    }
}
