using System.Buffers;

namespace HeroMessaging.Utilities;

/// <summary>
/// Pooled <see cref="IBufferWriter{T}"/> for bytes backed by <see cref="ArrayPool{T}.Shared"/>.
/// Avoids heap array allocations and works on <c>netstandard2.0</c> where <c>ArrayBufferWriter&lt;T&gt;</c> is unavailable.
/// </summary>
internal sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultInitialCapacity = 256;
    private byte[] _buffer;

    public PooledByteBufferWriter(int initialCapacity = DefaultInitialCapacity)
    {
        if (initialCapacity <= 0)
        {
            initialCapacity = DefaultInitialCapacity;
        }

        _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        WrittenCount = 0;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, WrittenCount);

    public int WrittenCount { get; private set; }

    public void Advance(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (WrittenCount > _buffer.Length - count)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        WrittenCount += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(WrittenCount);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(WrittenCount);
    }

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeHint));
        }

        if (sizeHint == 0)
        {
            sizeHint = 1;
        }

        if (_buffer.Length - WrittenCount >= sizeHint)
        {
            return;
        }

        int currentLength = _buffer.Length;
        int growBy = Math.Max(sizeHint, currentLength);
        int newSize = currentLength + growBy;
        if ((uint)newSize > int.MaxValue)
        {
            newSize = WrittenCount + sizeHint;
        }

        var newBuffer = ArrayPool<byte>.Shared.Rent(newSize);
        Buffer.BlockCopy(_buffer, 0, newBuffer, 0, WrittenCount);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = newBuffer;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        if (buffer.Length != 0)
        {
            _buffer = [];
            WrittenCount = 0;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
