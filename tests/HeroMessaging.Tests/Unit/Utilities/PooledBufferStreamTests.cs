using HeroMessaging.Internal;
using Xunit;

namespace HeroMessaging.Tests.Unit.Utilities;

[Trait("Category", "Unit")]
public sealed class PooledBufferStreamTests
{
    [Fact]
    public void WriteAndGrow_PreservesExactBytes()
    {
        using var stream = new PooledBufferStream(initialCapacity: 8);
        var payload = Enumerable.Range(0, 512).Select(i => (byte)(i & 0xFF)).ToArray();

        stream.WriteByte(0xAA);
        stream.Write(payload, 0, payload.Length);
        stream.Write(payload.AsSpan(0, 32));

        Assert.Equal(1 + payload.Length + 32, stream.WrittenCount);
        Assert.Equal(0xAA, stream.WrittenSpan[0]);
        Assert.True(stream.WrittenSpan.Slice(1, payload.Length).SequenceEqual(payload));
        Assert.True(stream.WrittenSpan.Slice(1 + payload.Length, 32).SequenceEqual(payload.AsSpan(0, 32)));
    }

    [Fact]
    public void MaxSizeExceeded_ThrowsInvalidOperationException()
    {
        using var stream = new PooledBufferStream(initialCapacity: 16, maxSize: 32);
        stream.Write(new byte[24], 0, 24);

        Assert.Throws<InvalidOperationException>(() => stream.Write(new byte[16], 0, 16));
        Assert.Equal(24, stream.WrittenCount);
    }

    [Fact]
    public void DisposedStream_RejectsFurtherWrites()
    {
        var stream = new PooledBufferStream(16);
        stream.Dispose();

        Assert.False(stream.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(1));
    }
}
