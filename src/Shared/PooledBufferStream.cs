namespace HeroMessaging.Internal;

/// <summary>
/// Write-only forward-only <see cref="Stream"/> backed by <see cref="PooledByteBufferWriter"/>.
/// Eliminates heap-allocated <see cref="MemoryStream"/> buffers on serialization and compression hot paths.
/// </summary>
internal class PooledBufferStream : Stream
{
    private readonly PooledByteBufferWriter _writer;
    private readonly int _maxSize;
    private bool _disposed;

    public PooledBufferStream(int initialCapacity = 256, int maxSize = 0)
    {
        if (maxSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSize));
        }

        _writer = new PooledByteBufferWriter(initialCapacity);
        _maxSize = maxSize;
    }

    public ReadOnlySpan<byte> WrittenSpan => _writer.WrittenSpan;

    public int WrittenCount => _writer.WrittenCount;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => !_disposed;

    public override long Length => _writer.WrittenCount;

    public override long Position
    {
        get => _writer.WrittenCount;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void WriteByte(byte value)
    {
        EnsureNotDisposed();
        EnsureMaxSize(1);
        var span = _writer.GetSpan(1);
        span[0] = value;
        _writer.Advance(1);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        EnsureNotDisposed();
        if (buffer is null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }

        if (offset < 0 || count < 0 || offset > buffer.Length - count)
        {
            throw new ArgumentOutOfRangeException(count < 0 ? nameof(count) : nameof(offset));
        }

        if (count == 0)
        {
            return;
        }

        EnsureMaxSize(count);
        buffer.AsSpan(offset, count).CopyTo(_writer.GetSpan(count));
        _writer.Advance(count);
    }

#if !NETSTANDARD2_0
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureNotDisposed();
        if (buffer.IsEmpty)
        {
            return;
        }

        EnsureMaxSize(buffer.Length);
        buffer.CopyTo(_writer.GetSpan(buffer.Length));
        _writer.Advance(buffer.Length);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask(Task.FromCanceled(cancellationToken));
        }

        Write(buffer.Span);
        return default;
    }
#endif

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PooledBufferStream));
        }
    }

    private void EnsureMaxSize(int additionalBytes)
    {
        if (_maxSize > 0 && (long)_writer.WrittenCount + additionalBytes > _maxSize)
        {
            throw new InvalidOperationException(
                $"Serialized output size ({(long)_writer.WrittenCount + additionalBytes} bytes) exceeds maximum allowed size ({_maxSize} bytes).");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _writer.Dispose();
        }

        base.Dispose(disposing);
    }
}
