using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Internal;

namespace HeroMessaging.Serialization.Json;

/// <summary>
/// JSON message serializer using System.Text.Json
/// </summary>
/// <remarks>
/// The NativeAOT constructors (<see cref="JsonSerializerContext"/> and <see cref="IJsonTypeInfoResolver"/>) do not
/// attach reflection-based converters such as <see cref="JsonStringEnumConverter"/> by default; configure enum or
/// custom converters via <see cref="JsonSourceGenerationOptionsAttribute"/> or <see cref="JsonSerializerOptions"/>.
/// Polymorphic serialization resolves metadata from the instance's concrete runtime type (so <c>JsonDerivedType</c>
/// discriminator metadata on a base/interface type is not emitted when the runtime type differs from <c>T</c>).
/// </remarks>
public class JsonMessageSerializer : IMessageSerializer
{
    private const int DefaultMaxDepth = 32;
    private readonly SerializationOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly JsonWriterOptions _writerOptions;
    private readonly JsonReaderOptions _readerOptions;
    private readonly ICompressionProvider _compressionProvider;
    private Utf8JsonWriter? _cachedWriter;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonMessageSerializer"/> class using reflection-based metadata when no <see cref="JsonSerializerOptions.TypeInfoResolver"/> is configured.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("JSON serialization and deserialization might require types that cannot be statically analyzed. Use the constructor accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
    [RequiresDynamicCode("JSON serialization and deserialization might require types that cannot be statically analyzed and might need runtime code generation. Use the constructor accepting JsonSerializerContext or IJsonTypeInfoResolver for NativeAOT.")]
#endif
    public JsonMessageSerializer(
        SerializationOptions? options = null,
        JsonSerializerOptions? jsonOptions = null,
        ICompressionProvider? compressionProvider = null)
    {
        _options = options ?? new SerializationOptions();
        _jsonOptions = EnsureTypeInfoResolver(jsonOptions);
        _writerOptions = CreateWriterOptions(jsonOptions);
        _readerOptions = CreateReaderOptions(jsonOptions);
        _compressionProvider = CreateCompressionProvider(options, compressionProvider);
    }

    /// <summary>
    /// Initializes a new NativeAOT-compatible instance of the <see cref="JsonMessageSerializer"/> class using a source-generated <see cref="JsonSerializerContext"/>.
    /// </summary>
    public JsonMessageSerializer(
        JsonSerializerContext context,
        SerializationOptions? options = null,
        ICompressionProvider? compressionProvider = null)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        _options = options ?? new SerializationOptions();
        _jsonOptions = context.Options;
        _writerOptions = CreateWriterOptions(context.Options);
        _readerOptions = CreateReaderOptions(context.Options);
        _compressionProvider = CreateCompressionProvider(options, compressionProvider);
    }

    /// <summary>
    /// Initializes a new NativeAOT-compatible instance of the <see cref="JsonMessageSerializer"/> class using an explicit <see cref="IJsonTypeInfoResolver"/>.
    /// </summary>
    public JsonMessageSerializer(
        IJsonTypeInfoResolver typeInfoResolver,
        SerializationOptions? options = null,
        JsonSerializerOptions? jsonOptions = null,
        ICompressionProvider? compressionProvider = null)
    {
        if (typeInfoResolver is null)
        {
            throw new ArgumentNullException(nameof(typeInfoResolver));
        }

        _options = options ?? new SerializationOptions();
        _jsonOptions = jsonOptions is not null
            ? new JsonSerializerOptions(jsonOptions) { TypeInfoResolver = typeInfoResolver }
            : CreateAotDefaultOptions(typeInfoResolver);
        _writerOptions = CreateWriterOptions(jsonOptions);
        _readerOptions = CreateReaderOptions(jsonOptions);
        _compressionProvider = CreateCompressionProvider(options, compressionProvider);
    }
    /// <summary>
    /// Gets content type.
    /// </summary>

    public string ContentType => "application/json";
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

            var data = SerializeToBytes(message);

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

    private byte[] SerializeToBytes<T>(T message)
    {
        using var bufferWriter = new PooledByteBufferWriter();
        WriteJson(bufferWriter, message);

        if (_options.MaxMessageSize > 0 && bufferWriter.WrittenCount > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Serialized message size ({bufferWriter.WrittenCount} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }

        return bufferWriter.WrittenSpan.ToArray();
    }

    private void WriteJson<T>(IBufferWriter<byte> bufferWriter, T message)
    {
        var writer = Interlocked.Exchange(ref _cachedWriter, null);
        if (writer is not null)
        {
            writer.Reset(bufferWriter);
        }
        else
        {
            writer = new Utf8JsonWriter(bufferWriter, _writerOptions);
        }

        var completed = false;
        try
        {
            SerializeToWriter(writer, message);
            writer.Flush();
            completed = true;
        }
        finally
        {
            if (completed)
            {
                writer.Reset();
                var previous = Interlocked.Exchange(ref _cachedWriter, writer);
                previous?.Dispose();
            }
            else
            {
                writer.Dispose();
            }
        }
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var bufferWriter = new PooledByteBufferWriter(destination.Length);
        WriteJson(bufferWriter, message);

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
            WriteJson(bufferWriter, message);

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
        // Estimate 4KB for typical messages
        return 4096;
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class
    {
        if (data.IsEmpty) return default!;

        EnsureMessageSize(data.Length);
        var reader = new Utf8JsonReader(data, _readerOptions);
        var typeInfo = (JsonTypeInfo<T>)_jsonOptions.GetTypeInfo(typeof(T));
        var result = JsonSerializer.Deserialize(ref reader, typeInfo)!;
        EnsureEndOfData(ref reader);
        return result;
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public object? Deserialize(ReadOnlySpan<byte> data, Type messageType)
    {
        if (data.IsEmpty) return null;

        EnsureMessageSize(data.Length);
        var reader = new Utf8JsonReader(data, _readerOptions);
        var typeInfo = _jsonOptions.GetTypeInfo(messageType);
        var result = JsonSerializer.Deserialize(ref reader, typeInfo);
        EnsureEndOfData(ref reader);
        return result;
    }

    private static void EnsureEndOfData(ref Utf8JsonReader reader)
    {
        if (reader.Read())
        {
            throw new JsonException($"Unexpected trailing JSON token '{reader.TokenType}' after the end of the JSON value.");
        }
    }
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
            return new ValueTask<T>(Deserialize<T>(data));
        }
        catch (Exception ex)
        {
            return FromException<T>(ex);
        }
    }

    private async ValueTask<T> DecompressAndDeserializeAsync<T>(byte[] data, CancellationToken cancellationToken) where T : class
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return Deserialize<T>(data);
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
            return new ValueTask<object?>(Deserialize(data, messageType));
        }
        catch (Exception ex)
        {
            return FromException<object?>(ex);
        }
    }

    private async ValueTask<object?> DecompressAndDeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken)
    {
        data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        return Deserialize(data, messageType);
    }

    private void EnsureMessageSize(int length)
    {
        if (_options.MaxMessageSize > 0 && length > _options.MaxMessageSize)
        {
            throw new InvalidOperationException($"Message size ({length} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
        }
    }

    private static JsonWriterOptions CreateWriterOptions(JsonSerializerOptions? options)
    {
        var writerOptions = new JsonWriterOptions
        {
            Indented = options?.WriteIndented ?? false,
            Encoder = options?.Encoder,
            MaxDepth = options is null ? DefaultMaxDepth : options.MaxDepth
        };

#if NET9_0_OR_GREATER
        if (options is not null)
        {
            writerOptions.IndentCharacter = options.IndentCharacter;
            writerOptions.IndentSize = options.IndentSize;
            writerOptions.NewLine = options.NewLine;
        }
#endif

        return writerOptions;
    }

    private static JsonReaderOptions CreateReaderOptions(JsonSerializerOptions? options) => new()
    {
        AllowTrailingCommas = options?.AllowTrailingCommas ?? false,
        CommentHandling = options?.ReadCommentHandling ?? JsonCommentHandling.Disallow,
        MaxDepth = options is null ? DefaultMaxDepth : options.MaxDepth
    };

    private void SerializeToWriter<T>(Utf8JsonWriter writer, T message)
    {
        var runtimeType = message!.GetType();
        if (runtimeType == typeof(T) && _jsonOptions.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> exactTypeInfo)
        {
            JsonSerializer.Serialize(writer, message, exactTypeInfo);
        }
        else
        {
            JsonSerializer.Serialize(writer, message, _jsonOptions.GetTypeInfo(runtimeType));
        }
    }

    private static ICompressionProvider CreateCompressionProvider(SerializationOptions? options, ICompressionProvider? compressionProvider) =>
        compressionProvider ?? new GZipCompressionProvider(
            options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("JSON serialization and deserialization might require types that cannot be statically analyzed.")]
    [RequiresDynamicCode("JSON serialization and deserialization might require types that cannot be statically analyzed and might need runtime code generation.")]
#endif
    private static JsonSerializerOptions EnsureTypeInfoResolver(JsonSerializerOptions? options)
    {
        if (options is null)
        {
            return CreateDefaultOptions();
        }

        return options.TypeInfoResolver is not null
            ? options
            : new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    }

    private static JsonSerializerOptions CreateAotDefaultOptions(IJsonTypeInfoResolver typeInfoResolver) => new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = DefaultMaxDepth,
        TypeInfoResolver = typeInfoResolver
    };

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("JSON serialization and deserialization might require types that cannot be statically analyzed.")]
    [RequiresDynamicCode("JSON serialization and deserialization might require types that cannot be statically analyzed and might need runtime code generation.")]
#endif
    private static JsonSerializerOptions CreateDefaultOptions()
    {
        return new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters =
            {
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)
            },
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            MaxDepth = DefaultMaxDepth,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
    }
}
