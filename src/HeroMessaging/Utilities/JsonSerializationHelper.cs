using System;
using System.Buffers;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
#endif
using System.Text;
using System.Text.Json;
#if NET8_0_OR_GREATER
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
#endif
using HeroMessaging.Internal;

namespace HeroMessaging.Utilities;

/// <summary>
/// Default implementation of IJsonSerializer using span-based APIs.
/// Reduces allocations in hot paths like storage and validation.
/// </summary>
public sealed class DefaultJsonSerializer : IJsonSerializer
{
    private readonly DefaultBufferPoolManager _bufferPool;
    private Utf8JsonWriter? _cachedWriter;
#if NET8_0_OR_GREATER
    private readonly JsonSerializerOptions _defaultOptions;
    private readonly IJsonTypeInfoResolver _defaultResolver;
    private readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> _resolvedOptionsCache = [];
#endif

    /// <summary>
    /// Creates a new instance of DefaultJsonSerializer using reflection-based JSON metadata when no resolver is supplied.
    /// </summary>
    /// <param name="bufferPool">Buffer pool manager for efficient memory allocation</param>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Reflection-based JSON metadata is not compatible with NativeAOT. Use the constructor accepting JsonSerializerContext or IJsonTypeInfoResolver.")]
    [RequiresDynamicCode("Reflection-based JSON metadata is not compatible with NativeAOT. Use the constructor accepting JsonSerializerContext or IJsonTypeInfoResolver.")]
#endif
    public DefaultJsonSerializer(DefaultBufferPoolManager bufferPool)
    {
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
#if NET8_0_OR_GREATER
        _defaultResolver = new DefaultJsonTypeInfoResolver();
        _defaultOptions = new JsonSerializerOptions { TypeInfoResolver = _defaultResolver };
#endif
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Creates a NativeAOT-compatible instance of <see cref="DefaultJsonSerializer"/> using a source-generated <see cref="JsonSerializerContext"/>.
    /// </summary>
    /// <param name="bufferPool">Buffer pool manager for efficient memory allocation.</param>
    /// <param name="context">The source-generated <see cref="JsonSerializerContext"/> providing metadata.</param>
    public DefaultJsonSerializer(DefaultBufferPoolManager bufferPool, JsonSerializerContext context)
    {
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
        ArgumentNullException.ThrowIfNull(context);
        _defaultOptions = context.Options;
        _defaultResolver = context.Options.TypeInfoResolver ?? context;
    }

    /// <summary>
    /// Creates a NativeAOT-compatible instance of <see cref="DefaultJsonSerializer"/> using an explicit <see cref="IJsonTypeInfoResolver"/>.
    /// </summary>
    /// <param name="bufferPool">Buffer pool manager for efficient memory allocation.</param>
    /// <param name="typeInfoResolver">The metadata resolver providing JSON type information.</param>
    public DefaultJsonSerializer(DefaultBufferPoolManager bufferPool, IJsonTypeInfoResolver typeInfoResolver)
    {
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
        ArgumentNullException.ThrowIfNull(typeInfoResolver);
        _defaultResolver = typeInfoResolver;
        _defaultOptions = new JsonSerializerOptions { TypeInfoResolver = typeInfoResolver };
    }

    private JsonSerializerOptions ResolveOptions(JsonSerializerOptions? options)
    {
        if (options is null)
        {
            return _defaultOptions;
        }

        if (options.TypeInfoResolver is not null)
        {
            return options;
        }

        return _resolvedOptionsCache.GetValue(options, key => new JsonSerializerOptions(key)
        {
            TypeInfoResolver = _defaultResolver
        });
    }
#endif

    private Utf8JsonWriter RentWriter(IBufferWriter<byte> bufferWriter, JsonSerializerOptions? options, out bool canReuse)
    {
        canReuse = options?.WriteIndented != true && options?.Encoder is null;
        if (canReuse)
        {
            var cached = Interlocked.Exchange(ref _cachedWriter, null);
            if (cached is not null)
            {
                cached.Reset(bufferWriter);
                return cached;
            }

            return new Utf8JsonWriter(bufferWriter);
        }

        var writerOptions = new JsonWriterOptions
        {
            Indented = options?.WriteIndented ?? false,
            Encoder = options?.Encoder
        };
        return new Utf8JsonWriter(bufferWriter, writerOptions);
    }

    private void ReturnWriter(Utf8JsonWriter writer, bool canReuse)
    {
        if (canReuse)
        {
            writer.Reset();
            var previous = Interlocked.CompareExchange(ref _cachedWriter, writer, null);
            if (previous is not null)
            {
                writer.Dispose();
            }
            return;
        }

        writer.Dispose();
    }

    /// <summary>
    /// Serializes an object to JSON and returns the UTF-8 string.
    /// Uses ArrayBufferWriter for zero-allocation byte generation.
    /// </summary>
    public string SerializeToString(object value, JsonSerializerOptions? options = null)
    {
        using var bufferWriter = new PooledByteBufferWriter();

        var writer = RentWriter(bufferWriter, options, out var canReuse);
        var succeeded = false;
        try
        {
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            JsonSerializer.Serialize(writer, value, resolved.GetTypeInfo(value.GetType()));
#else
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
#endif
            writer.Flush();
            succeeded = true;
        }
        finally
        {
            if (succeeded)
                ReturnWriter(writer, canReuse);
            else
                writer.Dispose();
        }

        // Convert UTF-8 bytes to string
        var utf8Bytes = bufferWriter.WrittenSpan;
#if NETSTANDARD2_0
        return Encoding.UTF8.GetString(utf8Bytes.ToArray());
#else
        return Encoding.UTF8.GetString(utf8Bytes);
#endif
    }

    /// <summary>
    /// Serializes an object to JSON and returns the UTF-8 string.
    /// Generic version for better performance when type is known at compile time.
    /// </summary>
    public string SerializeToString<T>(T value, JsonSerializerOptions? options = null)
    {
        using var bufferWriter = new PooledByteBufferWriter();

        var writer = RentWriter(bufferWriter, options, out var canReuse);
        var succeeded = false;
        try
        {
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            var typeInfo = (JsonTypeInfo<T>)resolved.GetTypeInfo(typeof(T));
            JsonSerializer.Serialize(writer, value, typeInfo);
#else
            JsonSerializer.Serialize(writer, value, options);
#endif
            writer.Flush();
            succeeded = true;
        }
        finally
        {
            if (succeeded)
                ReturnWriter(writer, canReuse);
            else
                writer.Dispose();
        }

        // Convert UTF-8 bytes to string
        var utf8Bytes = bufferWriter.WrittenSpan;
#if NETSTANDARD2_0
        return Encoding.UTF8.GetString(utf8Bytes.ToArray());
#else
        return Encoding.UTF8.GetString(utf8Bytes);
#endif
    }

    /// <summary>
    /// Serializes an object to JSON and returns the UTF-8 string.
    /// Overload that accepts a runtime Type for polymorphic scenarios.
    /// </summary>
    public string SerializeToString(object value, Type type, JsonSerializerOptions? options = null)
    {
        using var bufferWriter = new PooledByteBufferWriter();

        var writer = RentWriter(bufferWriter, options, out var canReuse);
        var succeeded = false;
        try
        {
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            var effectiveType = type == typeof(object) && value is not null ? value.GetType() : type;
            JsonSerializer.Serialize(writer, value, resolved.GetTypeInfo(effectiveType));
#else
            JsonSerializer.Serialize(writer, value, type, options);
#endif
            writer.Flush();
            succeeded = true;
        }
        finally
        {
            if (succeeded)
                ReturnWriter(writer, canReuse);
            else
                writer.Dispose();
        }

        // Convert UTF-8 bytes to string
        var utf8Bytes = bufferWriter.WrittenSpan;
#if NETSTANDARD2_0
        return Encoding.UTF8.GetString(utf8Bytes.ToArray());
#else
        return Encoding.UTF8.GetString(utf8Bytes);
#endif
    }

#if !NETSTANDARD2_0
    /// <summary>
    /// Serializes an object to JSON UTF-8 bytes and writes to an ArrayBufferWriter.
    /// Allows caller to reuse the buffer or convert to string as needed.
    /// </summary>
    public void SerializeToBuffer<T>(T value, ArrayBufferWriter<byte> buffer, JsonSerializerOptions? options = null)
    {
        var writerOptions = new JsonWriterOptions
        {
            Indented = options?.WriteIndented ?? false,
            Encoder = options?.Encoder
        };

        using var writer = new Utf8JsonWriter(buffer, writerOptions);
#if NET8_0_OR_GREATER
        var resolved = ResolveOptions(options);
        var typeInfo = (JsonTypeInfo<T>)resolved.GetTypeInfo(typeof(T));
        JsonSerializer.Serialize(writer, value, typeInfo);
#else
        JsonSerializer.Serialize(writer, value, options);
#endif
    }
#endif

    /// <summary>
    /// Deserializes JSON from a UTF-8 string using span-based APIs with pooled buffers.
    /// Uses stack allocation for small JSON, pooled buffers for larger JSON.
    /// Most efficient option for deserialization hot paths.
    /// </summary>
    public T? DeserializeFromString<T>(string json, JsonSerializerOptions? options = null)
    {
        if (string.IsNullOrEmpty(json))
            return default;

        var maxByteCount = Encoding.UTF8.GetMaxByteCount(json.Length);

        if (maxByteCount <= _bufferPool.SmallBufferThreshold)
        {
            // Use stack allocation for small JSON (<= 1KB)
            Span<byte> utf8Bytes = stackalloc byte[maxByteCount];
#if NETSTANDARD2_0
            var rawBytes = Encoding.UTF8.GetBytes(json);
            rawBytes.AsSpan().CopyTo(utf8Bytes);
            var bytesWritten = rawBytes.Length;
#else
            var bytesWritten = Encoding.UTF8.GetBytes(json, utf8Bytes);
#endif

            var reader = new Utf8JsonReader(utf8Bytes[..bytesWritten]);
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            var typeInfo = (JsonTypeInfo<T>)resolved.GetTypeInfo(typeof(T));
            return JsonSerializer.Deserialize(ref reader, typeInfo);
#else
            return JsonSerializer.Deserialize<T>(ref reader, options);
#endif
        }
        else
        {
            // Use pooled buffer for larger JSON
            using var pooledBuffer = _bufferPool.Rent(maxByteCount);
#if NETSTANDARD2_0
            var utf8Bytes = Encoding.UTF8.GetBytes(json);
            utf8Bytes.CopyTo(pooledBuffer.Span);
            var bytesWritten = utf8Bytes.Length;
#else
            var bytesWritten = Encoding.UTF8.GetBytes(json, pooledBuffer.Span);
#endif

            var reader = new Utf8JsonReader(pooledBuffer.Span[..bytesWritten]);
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            var typeInfo = (JsonTypeInfo<T>)resolved.GetTypeInfo(typeof(T));
            return JsonSerializer.Deserialize(ref reader, typeInfo);
#else
            return JsonSerializer.Deserialize<T>(ref reader, options);
#endif
        }
    }

    /// <summary>
    /// Deserializes JSON from a UTF-8 string to a specific type using pooled buffers.
    /// Uses stack allocation for small JSON, pooled buffers for larger JSON.
    /// </summary>
    public object? DeserializeFromString(string json, Type type, JsonSerializerOptions? options = null)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        var maxByteCount = Encoding.UTF8.GetMaxByteCount(json.Length);

        if (maxByteCount <= _bufferPool.SmallBufferThreshold)
        {
            // Use stack allocation for small JSON (<= 1KB)
            Span<byte> utf8Bytes = stackalloc byte[maxByteCount];
#if NETSTANDARD2_0
            var rawBytes = Encoding.UTF8.GetBytes(json);
            rawBytes.AsSpan().CopyTo(utf8Bytes);
            var bytesWritten = rawBytes.Length;
#else
            var bytesWritten = Encoding.UTF8.GetBytes(json, utf8Bytes);
#endif

            var reader = new Utf8JsonReader(utf8Bytes[..bytesWritten]);
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            return JsonSerializer.Deserialize(ref reader, resolved.GetTypeInfo(type));
#else
            return JsonSerializer.Deserialize(ref reader, type, options);
#endif
        }
        else
        {
            // Use pooled buffer for larger JSON
            using var pooledBuffer = _bufferPool.Rent(maxByteCount);
#if NETSTANDARD2_0
            var utf8Bytes = Encoding.UTF8.GetBytes(json);
            utf8Bytes.CopyTo(pooledBuffer.Span);
            var bytesWritten = utf8Bytes.Length;
#else
            var bytesWritten = Encoding.UTF8.GetBytes(json, pooledBuffer.Span);
#endif

            var reader = new Utf8JsonReader(pooledBuffer.Span[..bytesWritten]);
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            return JsonSerializer.Deserialize(ref reader, resolved.GetTypeInfo(type));
#else
            return JsonSerializer.Deserialize(ref reader, type, options);
#endif
        }
    }

    /// <summary>
    /// Gets the size in bytes of the JSON representation without creating a string.
    /// Useful for validation and metrics.
    /// </summary>
    public int GetJsonByteCount<T>(T value, JsonSerializerOptions? options = null)
    {
        using var bufferWriter = new PooledByteBufferWriter();

        var writer = RentWriter(bufferWriter, options, out var canReuse);
        var succeeded = false;
        try
        {
#if NET8_0_OR_GREATER
            var resolved = ResolveOptions(options);
            var typeInfo = (JsonTypeInfo<T>)resolved.GetTypeInfo(typeof(T));
            JsonSerializer.Serialize(writer, value, typeInfo);
#else
            JsonSerializer.Serialize(writer, value, options);
#endif
            writer.Flush();
            succeeded = true;
        }
        finally
        {
            if (succeeded)
                ReturnWriter(writer, canReuse);
            else
                writer.Dispose();
        }

        return bufferWriter.WrittenCount;
    }
}
