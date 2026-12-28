using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Internal;

namespace HeroMessaging.Serialization.Json;

/// <summary>
/// JSON message serializer using System.Text.Json
/// </summary>
public class JsonMessageSerializer(
    SerializationOptions? options = null,
    JsonSerializerOptions? jsonOptions = null,
    ICompressionProvider? compressionProvider = null) : IMessageSerializer
{
    private const int DefaultMaxDepth = 32;
    private readonly SerializationOptions _options = options ?? new SerializationOptions();
    private readonly JsonSerializerOptions _jsonOptions = jsonOptions ?? CreateDefaultOptions();
    private readonly JsonWriterOptions _writerOptions = CreateWriterOptions(jsonOptions);
    private readonly JsonReaderOptions _readerOptions = CreateReaderOptions(jsonOptions);
    private readonly ICompressionProvider _compressionProvider = compressionProvider ?? new GZipCompressionProvider(
        options is { MaxMessageSize: > 0 } ? options.MaxMessageSize : GZipCompressionProvider.DefaultMaxDecompressedSize);
    /// <summary>
    /// Gets content type.
    /// </summary>

    public string ContentType => "application/json";
    /// <summary>
    /// Executes serialize async.
    /// </summary>

    public async ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (message == null)
        {
            return [];
        }

        byte[] data;
        using (var bufferWriter = new PooledByteBufferWriter())
        {
            using (var writer = new Utf8JsonWriter(bufferWriter, _writerOptions))
            {
                JsonSerializer.Serialize(writer, message, _jsonOptions);
            }

            if (_options.MaxMessageSize > 0 && bufferWriter.WrittenCount > _options.MaxMessageSize)
            {
                throw new InvalidOperationException($"Serialized message size ({bufferWriter.WrittenCount} bytes) exceeds maximum allowed size ({_options.MaxMessageSize} bytes)");
            }

            data = bufferWriter.WrittenSpan.ToArray();
        }

        if (_options.EnableCompression)
        {
            data = await _compressionProvider.CompressAsync(data, _options.CompressionLevel, cancellationToken).ConfigureAwait(false);
        }

        return data;
    }
    /// <summary>
    /// Executes serialize.
    /// </summary>

    public int Serialize<T>(T message, Span<byte> destination)
    {
        if (message == null) return 0;

        using var bufferWriter = new PooledByteBufferWriter(destination.Length);
        using var writer = new Utf8JsonWriter(bufferWriter, _writerOptions);
        JsonSerializer.Serialize(writer, message, _jsonOptions);
        writer.Flush();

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
        try
        {
            bytesWritten = Serialize(message, destination);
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
        return JsonSerializer.Deserialize<T>(ref reader, _jsonOptions)!;
    }
    /// <summary>
    /// Executes deserialize.
    /// </summary>

    public object? Deserialize(ReadOnlySpan<byte> data, Type messageType)
    {
        if (data.IsEmpty) return null;

        EnsureMessageSize(data.Length);
        var reader = new Utf8JsonReader(data, _readerOptions);
        return JsonSerializer.Deserialize(ref reader, messageType, _jsonOptions);
    }
    /// <summary>
    /// Executes deserialize async.
    /// </summary>

    public async ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class
    {
        if (data == null || data.Length == 0)
        {
            return default!;
        }

        if (_options.EnableCompression)
        {
            data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        }

        return Deserialize<T>(data);
    }
    /// <summary>
    /// Executes deserialize async.
    /// </summary>

    public async ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }

        if (_options.EnableCompression)
        {
            data = await _compressionProvider.DecompressAsync(data, cancellationToken).ConfigureAwait(false);
        }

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
            MaxDepth = DefaultMaxDepth
        };
    }
}
