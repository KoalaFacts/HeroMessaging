using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Internal;
using ProtoBuf;
using ProtoBuf.Meta;
using System;
using System.Buffers;
using System.Collections.Concurrent;

namespace HeroMessaging.Serialization.Protobuf;

/// <summary>
/// Type registry for safe type resolution during deserialization.
/// Only explicitly registered types can be deserialized to prevent type injection attacks.
/// </summary>
public sealed class ProtobufTypeRegistry
{
    private readonly ConcurrentDictionary<string, Type> _allowedTypes = new();

    /// <summary>
    /// Registers a type as allowed for deserialization
    /// </summary>
    public ProtobufTypeRegistry Register<T>() where T : class
    {
        var type = typeof(T);
        var typeName = type.AssemblyQualifiedName;
        if (!string.IsNullOrEmpty(typeName))
        {
            _allowedTypes[typeName] = type;
        }
        // Also register by full name for flexibility
        _allowedTypes[type.FullName ?? type.Name] = type;
        return this;
    }

    /// <summary>
    /// Registers a type as allowed for deserialization
    /// </summary>
    public ProtobufTypeRegistry Register(Type type)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(type);
#else
        if (type is null)
        {
            throw new ArgumentNullException(nameof(type));
        }
#endif
        var typeName = type.AssemblyQualifiedName;
        if (!string.IsNullOrEmpty(typeName))
        {
            _allowedTypes[typeName] = type;
        }
        _allowedTypes[type.FullName ?? type.Name] = type;
        return this;
    }

    /// <summary>
    /// Attempts to resolve a type name to an allowed type.
    /// Returns null if the type is not registered (safe default).
    /// </summary>
    public Type? TryResolve(string? typeName)
    {
        if (typeName is null || typeName.Length == 0)
            return null;

        return _allowedTypes.TryGetValue(typeName, out var type) ? type : null;
    }

    /// <summary>
    /// Creates a new registry with common HeroMessaging types pre-registered
    /// </summary>
    public static ProtobufTypeRegistry CreateDefault() => new();
}

/// <summary>
/// Protocol Buffers serializer for efficient binary serialization
/// </summary>
public class ProtobufMessageSerializer(
    SerializationOptions? options = null,
    RuntimeTypeModel? typeModel = null,
    ICompressionProvider? compressionProvider = null) : IMessageSerializer
{
    private readonly SerializationOptions _options = options ?? new SerializationOptions();
    private readonly RuntimeTypeModel _typeModel = typeModel ?? CreateDefaultTypeModel();
    private readonly ICompressionProvider _compressionProvider = compressionProvider ?? new GZipCompressionProvider(
        options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);

    private static RuntimeTypeModel CreateDefaultTypeModel()
    {
        var model = RuntimeTypeModel.Create();
        // Add AOT-compatible DateTimeOffset serializer preserving the legacy surrogate wire format
        model.Add(typeof(DateTimeOffset), false).SerializerType = typeof(DateTimeOffsetSerializer);
        return model;
    }
    /// <summary>
    /// Gets content type.
    /// </summary>

    public string ContentType => "application/x-protobuf";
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

            using var stream = new PooledBufferStream();
            _typeModel.Serialize(stream, message);
            var data = stream.WrittenSpan.ToArray();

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
            return new ValueTask<T>(DeserializeCore<T>(data));
        }
        catch (Exception ex)
        {
            return FromException<T>(ex);
        }
    }

    private async ValueTask<T> DecompressAndDeserializeAsync<T>(byte[] data, CancellationToken cancellationToken) where T : class
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return DeserializeCore<T>(data);
    }

    private T DeserializeCore<T>(byte[] data) where T : class
    {
        EnsureMessageSize(data.Length);
        using var stream = new MemoryStream(data);
        return _typeModel.Deserialize<T>(stream);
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
            return new ValueTask<object?>(DeserializeCore(data, messageType));
        }
        catch (Exception ex)
        {
            return FromException<object?>(ex);
        }
    }

    private async ValueTask<object?> DecompressAndDeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken)
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return DeserializeCore(data, messageType);
    }

    private object? DeserializeCore(byte[] data, Type messageType)
    {
        EnsureMessageSize(data.Length);
        using var stream = new MemoryStream(data);
        return _typeModel.Deserialize(stream, null, messageType);
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var stream = new PooledBufferStream(Math.Max(destination.Length, 256));
        _typeModel.Serialize(stream, message);

        var bytesWritten = stream.WrittenCount;
        if (_options.MaxMessageSize > 0 && bytesWritten > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Serialized message size ({bytesWritten} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }

        if (bytesWritten > destination.Length)
        {
            throw new ArgumentException($"Destination buffer too small. Required: {bytesWritten}, Available: {destination.Length}");
        }

        stream.WrittenSpan.CopyTo(destination);
        return bytesWritten;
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
            using var stream = new PooledBufferStream(Math.Max(destination.Length, 256));
            _typeModel.Serialize(stream, message);

            var written = stream.WrittenCount;
            if ((_options.MaxMessageSize > 0 && written > _options.MaxMessageSize) ||
                written > destination.Length)
            {
                bytesWritten = 0;
                return false;
            }

            stream.WrittenSpan.CopyTo(destination);
            bytesWritten = written;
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
        // Protobuf is compact - estimate 2KB for most messages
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
            using var stream = new MemoryStream(rented, 0, data.Length, writable: false);
            return _typeModel.Deserialize<T>(stream)!;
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
            using var stream = new MemoryStream(rented, 0, data.Length, writable: false);
            return _typeModel.Deserialize(stream, null, messageType);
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
}

/// <summary>
/// Protobuf serializer with type information included for polymorphic scenarios.
/// SECURITY: Uses ProtobufTypeRegistry to prevent type injection attacks.
/// Only explicitly registered types can be deserialized.
/// </summary>
public class TypedProtobufMessageSerializer(
    SerializationOptions? options = null,
    RuntimeTypeModel? typeModel = null,
    ICompressionProvider? compressionProvider = null,
    ProtobufTypeRegistry? typeRegistry = null) : IMessageSerializer
{
    private readonly SerializationOptions _options = options ?? new SerializationOptions();
    private readonly RuntimeTypeModel _typeModel = typeModel ?? CreateDefaultTypeModel();
    private readonly ICompressionProvider _compressionProvider = compressionProvider ?? new GZipCompressionProvider(
        options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);
    private readonly ProtobufTypeRegistry _typeRegistry = typeRegistry ?? ProtobufTypeRegistry.CreateDefault();
    /// <summary>
    /// Executes create default type model.
    /// </summary>

    private static RuntimeTypeModel CreateDefaultTypeModel()
    {
        var model = RuntimeTypeModel.Create();
        // Add AOT-compatible DateTimeOffset serializer preserving the legacy surrogate wire format
        model.Add(typeof(DateTimeOffset), false).SerializerType = typeof(DateTimeOffsetSerializer);
        return model;
    }
    /// <summary>
    /// Gets content type.
    /// </summary>

    public string ContentType => "application/x-protobuf-typed";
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

            using var stream = new PooledBufferStream();

            if (_options.IncludeTypeInformation && message != null)
            {
                // Write type information
                var typeName = message.GetType().AssemblyQualifiedName ?? "";
                Serializer.SerializeWithLengthPrefix(stream, typeName, PrefixStyle.Base128);
            }

            // Write the actual message
            _typeModel.SerializeWithLengthPrefix(stream, message, typeof(T), PrefixStyle.Base128, 0);

            var data = stream.WrittenSpan.ToArray();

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
            return new ValueTask<T>(DeserializeCore<T>(data));
        }
        catch (Exception ex)
        {
            return FromException<T>(ex);
        }
    }

    private async ValueTask<T> DecompressAndDeserializeAsync<T>(byte[] data, CancellationToken cancellationToken) where T : class
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return DeserializeCore<T>(data);
    }

    private T DeserializeCore<T>(byte[] data) where T : class
    {
        EnsureMessageSize(data.Length);
        using var stream = new MemoryStream(data);

        if (_options.IncludeTypeInformation)
        {
            // Skip type information if present
            Serializer.DeserializeWithLengthPrefix<string>(stream, PrefixStyle.Base128);
        }

        return (T?)_typeModel.DeserializeWithLengthPrefix(stream, null, typeof(T), PrefixStyle.Base128, 0)!;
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
            return new ValueTask<object?>(DeserializeCore(data, messageType));
        }
        catch (Exception ex)
        {
            return FromException<object?>(ex);
        }
    }

    private async ValueTask<object?> DecompressAndDeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken)
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return DeserializeCore(data, messageType);
    }

    private object? DeserializeCore(byte[] data, Type messageType)
    {
        EnsureMessageSize(data.Length);
        using var stream = new MemoryStream(data);

        if (_options.IncludeTypeInformation)
        {
            // Read type information - SECURITY: Only allow registered types
            var typeName = Serializer.DeserializeWithLengthPrefix<string>(stream, PrefixStyle.Base128);
            var resolvedType = _typeRegistry.TryResolve(typeName);
            if (resolvedType != null)
            {
                messageType = resolvedType;
            }
            // If type not in registry, fall back to the provided messageType (safe default)
        }

        return _typeModel.DeserializeWithLengthPrefix(stream, null, messageType, PrefixStyle.Base128, 0);
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var stream = new PooledBufferStream(Math.Max(destination.Length, 256));

        if (_options.IncludeTypeInformation && message != null)
        {
            var typeName = message.GetType().AssemblyQualifiedName ?? "";
            Serializer.SerializeWithLengthPrefix(stream, typeName, PrefixStyle.Base128);
        }

        _typeModel.SerializeWithLengthPrefix(stream, message, typeof(T), PrefixStyle.Base128, 0);

        var bytesWritten = stream.WrittenCount;
        if (_options.MaxMessageSize > 0 && bytesWritten > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Serialized message size ({bytesWritten} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }

        if (bytesWritten > destination.Length)
        {
            throw new ArgumentException($"Destination buffer too small. Required: {bytesWritten}, Available: {destination.Length}");
        }

        stream.WrittenSpan.CopyTo(destination);
        return bytesWritten;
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
            using var stream = new PooledBufferStream(Math.Max(destination.Length, 256));

            if (_options.IncludeTypeInformation && message != null)
            {
                var typeName = message.GetType().AssemblyQualifiedName ?? "";
                Serializer.SerializeWithLengthPrefix(stream, typeName, PrefixStyle.Base128);
            }

            _typeModel.SerializeWithLengthPrefix(stream, message, typeof(T), PrefixStyle.Base128, 0);

            var written = stream.WrittenCount;
            if ((_options.MaxMessageSize > 0 && written > _options.MaxMessageSize) ||
                written > destination.Length)
            {
                bytesWritten = 0;
                return false;
            }

            stream.WrittenSpan.CopyTo(destination);
            bytesWritten = written;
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
        // Protobuf with type info - estimate 2KB + overhead for type names
        return 2048 + 256;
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
            using var stream = new MemoryStream(rented, 0, data.Length, writable: false);

            if (_options.IncludeTypeInformation)
            {
                Serializer.DeserializeWithLengthPrefix<string>(stream, PrefixStyle.Base128);
            }

            return (T?)_typeModel.DeserializeWithLengthPrefix(stream, null, typeof(T), PrefixStyle.Base128, 0)!;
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
            using var stream = new MemoryStream(rented, 0, data.Length, writable: false);

            if (_options.IncludeTypeInformation)
            {
                // Read type information - SECURITY: Only allow registered types
                var typeName = Serializer.DeserializeWithLengthPrefix<string>(stream, PrefixStyle.Base128);
                var resolvedType = _typeRegistry.TryResolve(typeName);
                if (resolvedType != null)
                {
                    messageType = resolvedType;
                }
                // If type not in registry, fall back to the provided messageType (safe default)
            }

            return _typeModel.DeserializeWithLengthPrefix(stream, null, messageType, PrefixStyle.Base128, 0);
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
}
