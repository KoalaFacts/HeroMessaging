using System.Buffers;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Internal;
using MessagePack;
using MessagePack.Resolvers;

namespace HeroMessaging.Serialization.MessagePack;

/// <summary>
/// MessagePack serializer for high-performance binary serialization
/// </summary>
public class MessagePackMessageSerializer(SerializationOptions? options = null, MessagePackSerializerOptions? messagePackOptions = null) : IMessageSerializer
{
    private readonly SerializationOptions _options = options ?? new SerializationOptions();
    private readonly MessagePackSerializerOptions _messagePackOptions = messagePackOptions ?? CreateDefaultOptions();
    private readonly GZipCompressionProvider _compressionProvider = new(
        options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);

    ///<inheritdoc/>
    public string ContentType => "application/x-msgpack";

    ///<inheritdoc/>
    public ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (message == null)
            {
                return new ValueTask<byte[]>([]);
            }

            var data = MessagePackSerializer.Serialize(message, _messagePackOptions, cancellationToken);

            if (_options.MaxMessageSize > 0 && data.Length > _options.MaxMessageSize)
            {
                throw new InvalidOperationException($"Serialized message size ({data.Length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
            }

            if (_options.EnableCompression)
            {
                return CompressSerializedAsync(data, cancellationToken);
            }

            return new ValueTask<byte[]>(data);
        }
        catch (Exception ex)
        {
            return FromException<byte[]>(ex);
        }
    }

    private static ValueTask<TResult> FromException<TResult>(Exception exception) =>
#if NET5_0_OR_GREATER
        ValueTask.FromException<TResult>(exception);
#else
        new(Task.FromException<TResult>(exception));
#endif

    private async ValueTask<byte[]> CompressSerializedAsync(byte[] data, CancellationToken cancellationToken)
        => await _compressionProvider.CompressAsync(data, _options.CompressionLevel, cancellationToken).ConfigureAwait(false);

    ///<inheritdoc/>
    public ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class
    {
        if (data == null || data.Length == 0)
        {
            return new ValueTask<T>(default(T)!);
        }

        if (_options.EnableCompression)
        {
            return DecompressAndDeserializeAsync<T>(data, cancellationToken);
        }

        try
        {
            EnsureMessageSize(data.Length);
            return new ValueTask<T>(MessagePackSerializer.Deserialize<T>(data, _messagePackOptions, cancellationToken));
        }
        catch (Exception ex)
        {
            return FromException<T>(ex);
        }
    }

    private async ValueTask<T> DecompressAndDeserializeAsync<T>(byte[] data, CancellationToken cancellationToken) where T : class
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        EnsureMessageSize(data.Length);
        return MessagePackSerializer.Deserialize<T>(data, _messagePackOptions, cancellationToken);
    }

    ///<inheritdoc/>
    public ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            return new ValueTask<object?>((object?)null);
        }

        if (_options.EnableCompression)
        {
            return DecompressAndDeserializeAsync(data, messageType, cancellationToken);
        }

        try
        {
            EnsureMessageSize(data.Length);
            return new ValueTask<object?>(MessagePackSerializer.Deserialize(messageType, data, _messagePackOptions, cancellationToken));
        }
        catch (Exception ex)
        {
            return FromException<object?>(ex);
        }
    }

    private async ValueTask<object?> DecompressAndDeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken)
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        EnsureMessageSize(data.Length);
        return MessagePackSerializer.Deserialize(messageType, data, _messagePackOptions, cancellationToken);
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var bufferWriter = new PooledByteBufferWriter(destination.Length);
        MessagePackSerializer.Serialize(bufferWriter, message, _messagePackOptions);

        var written = bufferWriter.WrittenSpan;
        if (_options.MaxMessageSize > 0 && written.Length > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Serialized message size ({written.Length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }

        if (written.Length > destination.Length)
        {
            throw new ArgumentException($"Destination buffer too small. Required: {written.Length}, Available: {destination.Length}");
        }

        written.CopyTo(destination);
        return written.Length;
    }
    /// <summary>
    /// Executes try serialize.
    /// </summary>

    public bool TrySerialize<T>(T message, Span<byte> destination, out int bytesWritten)
    {
        if (message == null)
        {
            bytesWritten = 0;
            return true;
        }

        try
        {
            using var bufferWriter = new PooledByteBufferWriter(destination.Length);
            MessagePackSerializer.Serialize(bufferWriter, message, _messagePackOptions);

            var written = bufferWriter.WrittenSpan;
            if ((_options.MaxMessageSize > 0 && written.Length > _options.MaxMessageSize) ||
                written.Length > destination.Length)
            {
                bytesWritten = 0;
                return false;
            }

            written.CopyTo(destination);
            bytesWritten = written.Length;
            return true;
        }
        catch
        {
            bytesWritten = 0;
            return false;
        }
    }
    /// <summary>
    /// Executes get required buffer size.
    /// </summary>

    public int GetRequiredBufferSize<T>(T message)
    {
        // MessagePack is typically compact - estimate 2KB for most messages
        return 2048;
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class
    {
        if (data.IsEmpty) return default!;

        EnsureMessageSize(data.Length);
        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(rented);
            return MessagePackSerializer.Deserialize<T>(new ReadOnlyMemory<byte>(rented, 0, data.Length), _messagePackOptions)!;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public object? Deserialize(ReadOnlySpan<byte> data, Type messageType)
    {
        if (data.IsEmpty) return null;

        EnsureMessageSize(data.Length);
        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(rented);
            return MessagePackSerializer.Deserialize(messageType, new ReadOnlyMemory<byte>(rented, 0, data.Length), _messagePackOptions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private void EnsureMessageSize(int length)
    {
        if (_options.MaxMessageSize > 0 && length > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Message size ({length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }
    }

    private static MessagePackSerializerOptions CreateDefaultOptions()
    {
        return MessagePackSerializerOptions.Standard
            .WithResolver(ContractlessStandardResolver.Instance)
            .WithCompression(MessagePackCompression.Lz4BlockArray)
            .WithSecurity(MessagePackSecurity.UntrustedData);
    }
}

/// <summary>
/// MessagePack serializer with type-safe contracts (requires MessagePack attributes)
/// </summary>
public class ContractMessagePackSerializer(SerializationOptions? options = null, MessagePackSerializerOptions? messagePackOptions = null) : IMessageSerializer
{
    private readonly SerializationOptions _options = options ?? new SerializationOptions();
    /// <summary>
    /// Represents message pack options.
    /// </summary>
    private readonly MessagePackSerializerOptions _messagePackOptions = messagePackOptions ?? CreateDefaultOptions();
    private readonly GZipCompressionProvider _compressionProvider = new(
        options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);
    /// <summary>
    /// Gets content type.
    /// </summary>


    public string ContentType => "application/x-msgpack-contract";
    /// <summary>
    /// Executes serialize async.
    /// </summary>

    public ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (message == null)
            {
                return new ValueTask<byte[]>([]);
            }

            var data = MessagePackSerializer.Serialize(message, _messagePackOptions, cancellationToken);

            if (_options.MaxMessageSize > 0 && data.Length > _options.MaxMessageSize)
            {
                throw new InvalidOperationException($"Serialized message size ({data.Length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
            }

            if (_options.EnableCompression)
            {
                return CompressSerializedAsync(data, cancellationToken);
            }

            return new ValueTask<byte[]>(data);
        }
        catch (Exception ex)
        {
            return FromException<byte[]>(ex);
        }
    }

    private static ValueTask<TResult> FromException<TResult>(Exception exception) =>
#if NET5_0_OR_GREATER
        ValueTask.FromException<TResult>(exception);
#else
        new(Task.FromException<TResult>(exception));
#endif

    private async ValueTask<byte[]> CompressSerializedAsync(byte[] data, CancellationToken cancellationToken)
        => await _compressionProvider.CompressAsync(data, _options.CompressionLevel, cancellationToken).ConfigureAwait(false);
    /// <summary>
    /// Executes deserialize async.
    /// </summary>

    public ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class
    {
        if (data == null || data.Length == 0)
        {
            return new ValueTask<T>(default(T)!);
        }

        if (_options.EnableCompression)
        {
            return DecompressAndDeserializeAsync<T>(data, cancellationToken);
        }

        try
        {
            EnsureMessageSize(data.Length);
            return new ValueTask<T>(MessagePackSerializer.Deserialize<T>(data, _messagePackOptions, cancellationToken));
        }
        catch (Exception ex)
        {
            return FromException<T>(ex);
        }
    }

    private async ValueTask<T> DecompressAndDeserializeAsync<T>(byte[] data, CancellationToken cancellationToken) where T : class
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        EnsureMessageSize(data.Length);
        return MessagePackSerializer.Deserialize<T>(data, _messagePackOptions, cancellationToken);
    }
    /// <summary>
    /// Executes deserialize async.
    /// </summary>

    public ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            return new ValueTask<object?>((object?)null);
        }

        if (_options.EnableCompression)
        {
            return DecompressAndDeserializeAsync(data, messageType, cancellationToken);
        }

        try
        {
            EnsureMessageSize(data.Length);
            return new ValueTask<object?>(MessagePackSerializer.Deserialize(messageType, data, _messagePackOptions, cancellationToken));
        }
        catch (Exception ex)
        {
            return FromException<object?>(ex);
        }
    }

    private async ValueTask<object?> DecompressAndDeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken)
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        EnsureMessageSize(data.Length);
        return MessagePackSerializer.Deserialize(messageType, data, _messagePackOptions, cancellationToken);
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var bufferWriter = new PooledByteBufferWriter(destination.Length);
        MessagePackSerializer.Serialize(bufferWriter, message, _messagePackOptions);

        var written = bufferWriter.WrittenSpan;
        if (_options.MaxMessageSize > 0 && written.Length > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Serialized message size ({written.Length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }

        if (written.Length > destination.Length)
        {
            throw new ArgumentException($"Destination buffer too small. Required: {written.Length}, Available: {destination.Length}");
        }

        written.CopyTo(destination);
        return written.Length;
    }
    /// <summary>
    /// Executes try serialize.
    /// </summary>

    public bool TrySerialize<T>(T message, Span<byte> destination, out int bytesWritten)
    {
        if (message == null)
        {
            bytesWritten = 0;
            return true;
        }

        try
        {
            using var bufferWriter = new PooledByteBufferWriter(destination.Length);
            MessagePackSerializer.Serialize(bufferWriter, message, _messagePackOptions);

            var written = bufferWriter.WrittenSpan;
            if ((_options.MaxMessageSize > 0 && written.Length > _options.MaxMessageSize) ||
                written.Length > destination.Length)
            {
                bytesWritten = 0;
                return false;
            }

            written.CopyTo(destination);
            bytesWritten = written.Length;
            return true;
        }
        catch
        {
            bytesWritten = 0;
            return false;
        }
    }
    /// <summary>
    /// Executes get required buffer size.
    /// </summary>

    public int GetRequiredBufferSize<T>(T message)
    {
        // MessagePack is typically compact - estimate 2KB for most messages
        return 2048;
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class
    {
        if (data.IsEmpty) return default!;

        EnsureMessageSize(data.Length);
        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(rented);
            return MessagePackSerializer.Deserialize<T>(new ReadOnlyMemory<byte>(rented, 0, data.Length), _messagePackOptions)!;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public object? Deserialize(ReadOnlySpan<byte> data, Type messageType)
    {
        if (data.IsEmpty) return null;

        EnsureMessageSize(data.Length);
        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(rented);
            return MessagePackSerializer.Deserialize(messageType, new ReadOnlyMemory<byte>(rented, 0, data.Length), _messagePackOptions);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private void EnsureMessageSize(int length)
    {
        if (_options.MaxMessageSize > 0 && length > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Message size ({length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }
    }

    private static MessagePackSerializerOptions CreateDefaultOptions()
    {
        // Use standard resolver which requires MessagePack attributes for better performance
        return MessagePackSerializerOptions.Standard
            .WithResolver(StandardResolver.Instance)
            .WithCompression(MessagePackCompression.Lz4BlockArray)
            .WithSecurity(MessagePackSecurity.UntrustedData);
    }
}
