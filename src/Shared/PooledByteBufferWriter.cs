using System.Buffers;

namespace HeroMessaging.Internal;

/// <summary>
/// Pooled <see cref="IBufferWriter{T}"/> for bytes backed by <see cref="ArrayPool{T}.Shared"/>.
/// Avoids heap array allocations and works on <c>netstandard2.0</c> where <c>ArrayBufferWriter&lt;T&gt;</c> is unavailable.
/// </summary>
internal sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int DefaultInitialCapacity = 256;
    private readonly ArrayPool<byte> _pool;
    private byte[] _buffer;
    private bool _disposed;

    public PooledByteBufferWriter(int initialCapacity = DefaultInitialCapacity)
        : this(ArrayPool<byte>.Shared, initialCapacity)
    {
    }

    internal PooledByteBufferWriter(ArrayPool<byte> pool, int initialCapacity = DefaultInitialCapacity)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        if (initialCapacity <= 0)
        {
            initialCapacity = DefaultInitialCapacity;
        }

        _buffer = _pool.Rent(initialCapacity);
        WrittenCount = 0;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, WrittenCount);

    public int WrittenCount { get; private set; }

    public void Advance(int count)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        }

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
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        }

        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(WrittenCount);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        }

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

        const int maxBufferLength = 0x7FFFFFC7;
        long required = (long)WrittenCount + sizeHint;
        if (required > maxBufferLength)
        {
            throw new OutOfMemoryException($"Requested buffer size ({required} bytes) exceeds maximum array length ({maxBufferLength} bytes).");
        }

        long doubled = Math.Max(_buffer.Length * 2L, required);
        int newSize = (int)Math.Min(doubled, maxBufferLength);

        var newBuffer = _pool.Rent(newSize);
        Buffer.BlockCopy(_buffer, 0, newBuffer, 0, WrittenCount);
        _pool.Return(_buffer, clearArray: true);
        _buffer = newBuffer;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var buffer = _buffer;
        if (buffer.Length != 0)
        {
            _buffer = [];
            WrittenCount = 0;
            _pool.Return(buffer, clearArray: true);
        }
    }
}
