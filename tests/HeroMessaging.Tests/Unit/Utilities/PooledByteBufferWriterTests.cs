using System.Buffers;
using HeroMessaging.Internal;
using Xunit;

namespace HeroMessaging.Tests.Unit.Utilities;

[Trait("Category", "Unit")]
public sealed class PooledByteBufferWriterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-256)]
    public void Constructor_NonPositiveInitialCapacity_FallsBackToDefaultAndWrites(int initialCapacity)
    {
        using var writer = new PooledByteBufferWriter(initialCapacity);

        var span = writer.GetSpan(4);
        span[0] = 1;
        span[1] = 2;
        span[2] = 3;
        span[3] = 4;
        writer.Advance(4);

        Assert.Equal(4, writer.WrittenCount);
        Assert.Equal([1, 2, 3, 4], writer.WrittenSpan.ToArray());
    }

    [Fact]
    public void GetSpanAndGetMemory_MultiStepGrowth_PreservesWrittenBytes()
    {
        using var writer = new PooledByteBufferWriter(8);
        var expected = new List<byte>();

        for (var chunk = 0; chunk < 16; chunk++)
        {
            var length = 64 + chunk * 37;
            var payload = Enumerable.Range(0, length).Select(i => (byte)((chunk * 17 + i) & 0xFF)).ToArray();
            if (chunk % 2 == 0)
            {
                var span = writer.GetSpan(length);
                payload.AsSpan().CopyTo(span);
            }
            else
            {
                var memory = writer.GetMemory(length);
                payload.AsMemory().CopyTo(memory);
            }

            writer.Advance(length);
            expected.AddRange(payload);
        }

        Assert.Equal(expected.Count, writer.WrittenCount);
        Assert.Equal(expected.ToArray(), writer.WrittenSpan.ToArray());
    }

    [Fact]
    public void GetSpan_ZeroSizeHint_ProvidesAtLeastOneByte()
    {
        using var writer = new PooledByteBufferWriter(16);

        var span = writer.GetSpan(0);
        Assert.True(span.Length >= 1);
        span[0] = 0xAB;
        writer.Advance(1);

        Assert.Equal([0xAB], writer.WrittenSpan.ToArray());
    }

    [Fact]
    public void Advance_NegativeOrPastEnd_ThrowsExpectedException()
    {
        using var writer = new PooledByteBufferWriter(16);

        Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(-1));

        var remaining = writer.GetSpan(1).Length;
        Assert.Throws<InvalidOperationException>(() => writer.Advance(remaining + 1));
    }

    [Fact]
    public void GetSpanAndGetMemory_NegativeSizeHint_ThrowsArgumentOutOfRangeException()
    {
        using var writer = new PooledByteBufferWriter(16);

        Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetSpan(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.GetMemory(-1));
    }

    [Fact]
    public void Dispose_ResetsStateAndIsIdempotent()
    {
        var writer = new PooledByteBufferWriter(16);
        var span = writer.GetSpan(3);
        span[0] = 10;
        span[1] = 20;
        span[2] = 30;
        writer.Advance(3);

        writer.Dispose();
        Assert.Equal(0, writer.WrittenCount);
        Assert.Equal(0, writer.WrittenSpan.Length);

        // Second dispose must be a safe no-op.
        writer.Dispose();
        Assert.Equal(0, writer.WrittenCount);
        Assert.Equal(0, writer.WrittenSpan.Length);
    }

    [Fact]
    public void GrowthAndDispose_ReturnBuffersWithClearArrayTrue()
    {
        var pool = new RecordingArrayPool();
        using (var writer = new PooledByteBufferWriter(pool, initialCapacity: 8))
        {
            var span = writer.GetSpan(64);
            span[..64].Fill(0x5A);
            writer.Advance(64);
        }

        Assert.True(pool.Returns.Count >= 2, $"Expected at least 2 buffer returns (growth + dispose), got {pool.Returns.Count}.");
        Assert.All(pool.Returns, entry => Assert.True(entry.ClearArray));
    }

    [Fact]
    public void OperationsAfterDispose_ThrowObjectDisposedException()
    {
        var writer = new PooledByteBufferWriter(16);
        writer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.GetSpan(1));
        Assert.Throws<ObjectDisposedException>(() => writer.GetMemory(1));
        Assert.Throws<ObjectDisposedException>(() => writer.Advance(0));
        // Repeated Dispose remains a safe no-op.
        writer.Dispose();
    }

    private sealed class RecordingArrayPool : ArrayPool<byte>
    {
        public List<(byte[] Array, bool ClearArray)> Returns { get; } = [];

        public override byte[] Rent(int minimumLength) => new byte[minimumLength];

        public override void Return(byte[] array, bool clearArray = false)
        {
            Returns.Add((array, clearArray));
            if (clearArray)
            {
                System.Array.Clear(array, 0, array.Length);
            }
        }
    }
}
