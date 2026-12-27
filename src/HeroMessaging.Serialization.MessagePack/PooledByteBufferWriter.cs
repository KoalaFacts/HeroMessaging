using System.Buffers;

namespace HeroMessaging.Serialization.MessagePack;

internal sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultInitialCapacity = 256;
    private byte[] _buffer;
    private int _index;

    public PooledByteBufferWriter(int initialCapacity = DefaultInitialCapacity)
    {
        if (initialCapacity <= 0)
        {
            initialCapacity = DefaultInitialCapacity;
        }

        _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        _index = 0;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _index);

    public void Advance(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (_index > _buffer.Length - count)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _index += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_index);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_index);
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

        if (_buffer.Length - _index >= sizeHint)
        {
            return;
        }

        int currentLength = _buffer.Length;
        int growBy = Math.Max(sizeHint, currentLength);
        int newSize = currentLength + growBy;
        if ((uint)newSize > int.MaxValue)
        {
            newSize = _index + sizeHint;
        }

        var newBuffer = ArrayPool<byte>.Shared.Rent(newSize);
        Buffer.BlockCopy(_buffer, 0, newBuffer, 0, _index);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = newBuffer;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        if (buffer.Length != 0)
        {
            _buffer = [];
            _index = 0;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
