using System.IO.Compression;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Json;
using Xunit;

namespace HeroMessaging.Serialization.Json.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class JsonSecurityBoundsTests
{
    public sealed class BoundedJsonPayload
    {
        public string Text { get; set; } = string.Empty;
    }

    private static byte[] CreateGZipBomb(int uncompressedBytes)
    {
        var raw = new byte[uncompressedBytes];
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }

    [Fact]
    public async Task JsonMessageSerializer_RejectsGZipBombExceedingMaxMessageSize()
    {
        var ct = TestContext.Current.CancellationToken;
        var bomb = CreateGZipBomb(2 * 1024 * 1024);
        var serializer = new JsonMessageSerializer(new SerializationOptions
        {
            EnableCompression = true,
            MaxMessageSize = 1024
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync<BoundedJsonPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync(bomb, typeof(BoundedJsonPayload), ct));
    }

    [Fact]
    public async Task JsonMessageSerializer_EnforcesInboundMaxMessageSizeOnUncompressedData()
    {
        var ct = TestContext.Current.CancellationToken;
        var oversized = new byte[256];
        var serializer = new JsonMessageSerializer(new SerializationOptions { MaxMessageSize = 64 });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync<BoundedJsonPayload>(oversized, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync(oversized, typeof(BoundedJsonPayload), ct));
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Deserialize<BoundedJsonPayload>(oversized.AsSpan()));
        Assert.Throws<InvalidOperationException>(() =>
            serializer.Deserialize(oversized.AsSpan(), typeof(BoundedJsonPayload)));
    }

    [Fact]
    public void JsonMessageSerializer_SpanSerialize_EnforcesMaxSizeAndDestinationBounds()
    {
        var payload = new BoundedJsonPayload { Text = "this payload is longer than sixteen bytes" };
        var limited = new JsonMessageSerializer(new SerializationOptions { MaxMessageSize = 16 });
        var largeBuffer = new byte[256];
        Assert.Throws<InvalidOperationException>(() => limited.Serialize(payload, largeBuffer));

        var serializer = new JsonMessageSerializer();
        var tinyBuffer = new byte[4];
        Assert.Throws<ArgumentException>(() => serializer.Serialize(payload, tinyBuffer));
        Assert.False(serializer.TrySerialize(payload, tinyBuffer, out var written));
        Assert.Equal(0, written);
    }

    [Fact]
    public async Task JsonMessageSerializer_DirectUtf8RoundTrip_PreservesUnicodeAndCompression()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new BoundedJsonPayload { Text = "你好 HeroMessaging 🚀 café" };

        var uncompressed = new JsonMessageSerializer();
        var bytes = await uncompressed.SerializeAsync(original, ct);
        var roundTrip = await uncompressed.DeserializeAsync<BoundedJsonPayload>(bytes, ct);
        Assert.Equal(original.Text, roundTrip.Text);

        var untyped = Assert.IsType<BoundedJsonPayload>(
            await uncompressed.DeserializeAsync(bytes, typeof(BoundedJsonPayload), ct));
        Assert.Equal(original.Text, untyped.Text);

        var compressed = new JsonMessageSerializer(new SerializationOptions { EnableCompression = true, MaxMessageSize = 4096 });
        var compressedBytes = await compressed.SerializeAsync(original, ct);
        var decompressed = await compressed.DeserializeAsync<BoundedJsonPayload>(compressedBytes, ct);
        Assert.Equal(original.Text, decompressed.Text);
    }

    [Fact]
    public async Task JsonMessageSerializer_CustomWriterAndReaderOptions_ArePreserved()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new JsonMessageSerializer(jsonOptions: new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            MaxDepth = 8
        });

        var bytes = await serializer.SerializeAsync(new BoundedJsonPayload { Text = "indented" }, ct);
        var json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("\n", json);

        var spanBuffer = new byte[256];
        var written = serializer.Serialize(new BoundedJsonPayload { Text = "indented" }, spanBuffer);
        Assert.Contains("\n", System.Text.Encoding.UTF8.GetString(spanBuffer, 0, written));

        var withCommentAndComma = System.Text.Encoding.UTF8.GetBytes("/* comment */ { \"Text\": \"ok\", }");
        var parsed = await serializer.DeserializeAsync<BoundedJsonPayload>(withCommentAndComma, ct);
        Assert.Equal("ok", parsed.Text);
    }

    [Fact]
    public async Task JsonMessageSerializer_MaxDepthExceeded_ThrowsJsonException()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new JsonMessageSerializer(jsonOptions: new System.Text.Json.JsonSerializerOptions
        {
            MaxDepth = 2
        });

        var deeplyNested = System.Text.Encoding.UTF8.GetBytes("{\"a\":{\"b\":{\"c\":1}}}");

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
            await serializer.DeserializeAsync<object>(deeplyNested, ct));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
            await serializer.DeserializeAsync(deeplyNested, typeof(object), ct));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            serializer.Deserialize<object>(deeplyNested.AsSpan()));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            serializer.Deserialize(deeplyNested.AsSpan(), typeof(object)));
    }
}
