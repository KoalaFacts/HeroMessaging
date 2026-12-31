using System.Buffers;
using System.IO.Compression;
using HeroMessaging.Abstractions.Configuration;
using HeroMessaging.Internal;
using SysCompressionLevel = System.IO.Compression.CompressionLevel;
using CompressionLevel = HeroMessaging.Abstractions.Configuration.CompressionLevel;

namespace HeroMessaging.Abstractions.Serialization;

/// <summary>
/// Provides GZip compression and decompression for message serialization
/// </summary>
public class GZipCompressionProvider : ICompressionProvider
{
    /// <summary>
    /// Maximum decompressed size to prevent decompression bomb attacks (100MB default)
    /// </summary>
    public const int DefaultMaxDecompressedSize = 100 * 1024 * 1024;

    private readonly int _maxDecompressedSize;

    /// <summary>
    /// Creates a new GZipCompressionProvider with default maximum decompressed size (100MB)
    /// </summary>
    public GZipCompressionProvider() : this(DefaultMaxDecompressedSize)
    {
    }

    /// <summary>
    /// Creates a new GZipCompressionProvider with the specified maximum decompressed size
    /// </summary>
    /// <param name="maxDecompressedSize">Maximum allowed decompressed size in bytes (default: 100MB)</param>
    public GZipCompressionProvider(int maxDecompressedSize)
    {
        _maxDecompressedSize = maxDecompressedSize > 0 ? maxDecompressedSize : DefaultMaxDecompressedSize;
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> CompressAsync(
        byte[] data,
        CompressionLevel level,
        CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            return [];
        }

        using var output = new MemoryStream();

        var gzipLevel = MapCompressionLevel(level);

        using (var gzip = new GZipStream(output, gzipLevel))
        {
#if NETSTANDARD2_0
            await gzip.WriteAsync(data, 0, data.Length, cancellationToken).ConfigureAwait(false);
#else
            await gzip.WriteAsync(data, cancellationToken).ConfigureAwait(false);
#endif
        }

        return output.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> DecompressAsync(
        byte[] data,
        CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            return [];
        }

        using var input = new MemoryStream(data, writable: false);
        var initialCapacity = (int)Math.Min(Math.Max(data.Length * 2L, 256L), Math.Min(_maxDecompressedSize, 65536));
        using var output = new PooledByteBufferWriter(initialCapacity);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);

        long totalBytesRead = 0;

#if NETSTANDARD2_0
        var bufferSize = Math.Min(81920, _maxDecompressedSize == int.MaxValue ? int.MaxValue : _maxDecompressedSize + 1);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                var maxRead = (int)Math.Min(bufferSize, (_maxDecompressedSize - totalBytesRead) + 1L);
                var bytesRead = await gzip.ReadAsync(buffer, 0, maxRead, cancellationToken).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                totalBytesRead += bytesRead;
                if (totalBytesRead > _maxDecompressedSize)
                {
                    throw new InvalidOperationException(
                        $"Decompressed data exceeds maximum allowed size of {_maxDecompressedSize} bytes. " +
                        "This may indicate a decompression bomb attack.");
                }

                buffer.AsSpan(0, bytesRead).CopyTo(output.GetSpan(bytesRead));
                output.Advance(bytesRead);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
#else
        while (true)
        {
            var chunkSize = (int)Math.Min(16384L, (_maxDecompressedSize - totalBytesRead) + 1L);
            var memory = output.GetMemory(chunkSize)[..chunkSize];
            var bytesRead = await gzip.ReadAsync(memory, cancellationToken).ConfigureAwait(false);
            if (bytesRead <= 0)
            {
                break;
            }

            totalBytesRead += bytesRead;
            if (totalBytesRead > _maxDecompressedSize)
            {
                throw new InvalidOperationException(
                    $"Decompressed data exceeds maximum allowed size of {_maxDecompressedSize} bytes. " +
                    "This may indicate a decompression bomb attack.");
            }

            output.Advance(bytesRead);
        }
#endif

        return output.WrittenSpan.ToArray();
    }

    /// <inheritdoc />
    public int Compress(ReadOnlySpan<byte> source, Span<byte> destination, CompressionLevel level)
    {
        if (source.IsEmpty) return 0;

        var gzipLevel = MapCompressionLevel(level);

        using var output = new MemoryStream(destination.Length);
        using (var gzip = new GZipStream(output, gzipLevel, leaveOpen: true))
        {
#if NETSTANDARD2_0
            var temp = ArrayPool<byte>.Shared.Rent(source.Length);
            try
            {
                source.CopyTo(temp);
                gzip.Write(temp, 0, source.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp, clearArray: true);
            }
#else
            gzip.Write(source);
#endif
        }

        var bytesWritten = (int)output.Position;
        if (bytesWritten > destination.Length)
        {
            throw new ArgumentException($"Destination buffer too small. Required: {bytesWritten}, Available: {destination.Length}");
        }

        if (!output.TryGetBuffer(out var segment))
        {
            throw new InvalidOperationException("Compressed output buffer is unavailable.");
        }

        segment.AsSpan(0, bytesWritten).CopyTo(destination);
        return bytesWritten;
    }

    /// <inheritdoc />
    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, CompressionLevel level, out int bytesWritten)
    {
        try
        {
            bytesWritten = Compress(source, destination, level);
            return true;
        }
        catch (ArgumentException)
        {
            // Buffer too small - expected failure case
            bytesWritten = 0;
            return false;
        }
        // Let critical exceptions (OutOfMemoryException, etc.) propagate
    }

    /// <inheritdoc />
    public int GetMaxCompressedSize(ReadOnlySpan<byte> source, CompressionLevel level)
    {
        // GZip worst case: input size + 18 bytes header + 8 bytes footer + 0.1% for deflate overhead
        // Conservative estimate: input * 1.01 + 64 bytes
        return (int)(source.Length * 1.01) + 64;
    }

    /// <inheritdoc />
    public int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.IsEmpty) return 0;

        var inputBuffer = ArrayPool<byte>.Shared.Rent(source.Length);
        try
        {
            source.CopyTo(inputBuffer);
            using var input = new MemoryStream(inputBuffer, 0, source.Length, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);

            var totalRead = 0;
            int bytesRead;
#if NETSTANDARD2_0
            var readBuffer = ArrayPool<byte>.Shared.Rent(Math.Min(destination.Length == 0 ? 1 : destination.Length, 81920));
            try
            {
                while (totalRead < destination.Length)
                {
                    var remainingAllowed = (int)Math.Min(destination.Length - totalRead, (_maxDecompressedSize - (long)totalRead) + 1L);
                    if (remainingAllowed <= 0)
                    {
                        break;
                    }

                    var maxRead = Math.Min(readBuffer.Length, remainingAllowed);
                    bytesRead = gzip.Read(readBuffer, 0, maxRead);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    readBuffer.AsSpan(0, bytesRead).CopyTo(destination[totalRead..]);
                    totalRead += bytesRead;
                    if (totalRead > _maxDecompressedSize)
                    {
                        throw new InvalidOperationException(
                            $"Decompressed data exceeds maximum allowed size of {_maxDecompressedSize} bytes.");
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuffer, clearArray: true);
            }
#else
            while (totalRead < destination.Length)
            {
                var maxRead = (int)Math.Min(destination.Length - totalRead, (_maxDecompressedSize - (long)totalRead) + 1L);
                bytesRead = gzip.Read(destination.Slice(totalRead, maxRead));
                if (bytesRead <= 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > _maxDecompressedSize)
                {
                    throw new InvalidOperationException(
                        $"Decompressed data exceeds maximum allowed size of {_maxDecompressedSize} bytes.");
                }
            }
#endif

            if (totalRead == destination.Length && gzip.ReadByte() >= 0)
            {
                if (totalRead >= _maxDecompressedSize)
                {
                    throw new InvalidOperationException(
                        $"Decompressed data exceeds maximum allowed size of {_maxDecompressedSize} bytes.");
                }

                throw new ArgumentException("Destination buffer too small.", nameof(destination));
            }

            return totalRead;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inputBuffer, clearArray: true);
        }
    }

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        try
        {
            bytesWritten = Decompress(source, destination);
            return true;
        }
        catch (ArgumentException)
        {
            // Buffer too small - expected failure case
            bytesWritten = 0;
            return false;
        }
        catch (InvalidOperationException)
        {
            // Decompression bomb protection triggered - expected failure case
            bytesWritten = 0;
            return false;
        }
        // Let critical exceptions propagate
    }

    /// <summary>
    /// Maps the HeroMessaging compression level to System.IO.Compression level
    /// </summary>
    private static SysCompressionLevel MapCompressionLevel(CompressionLevel level)
    {
        // Note: Maximum is an alias for SmallestSize, so they map to the same value
        return level switch
        {
            CompressionLevel.None => SysCompressionLevel.NoCompression,
            CompressionLevel.Fastest => SysCompressionLevel.Fastest,
            CompressionLevel.Optimal => SysCompressionLevel.Optimal,
#if NET6_0_OR_GREATER
            CompressionLevel.SmallestSize => SysCompressionLevel.SmallestSize,
#else
            CompressionLevel.SmallestSize => SysCompressionLevel.Optimal,
#endif
            _ => SysCompressionLevel.Optimal
        };
    }
}
