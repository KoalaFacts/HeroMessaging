using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Json;
using Xunit;

namespace HeroMessaging.Serialization.Json.Tests.Unit;

internal sealed class ChaosJsonNode
{
    public string? Name { get; set; }
    public int Count { get; set; }
    public ChaosJsonNode? Child { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ChaosJsonNode))]
internal partial class ChaosJsonContext : JsonSerializerContext;

/// <summary>
/// Deterministic seeded chaos/adversarial security tests for JSON serialization and decompression.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class JsonChaosSecurityTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    private static bool IsAllowedChaosException(Exception ex) =>
        ex is JsonException or InvalidOperationException or ArgumentException;

    private static byte[] CompressGZip(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }

    [Fact]
    public async Task JsonSerializers_SeededRandomBytes_NeverThrowUnexpectedExceptions()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 10);
        var serializers = new[]
        {
            new JsonMessageSerializer(new SerializationOptions { MaxMessageSize = 8192 }),
            new JsonMessageSerializer(ChaosJsonContext.Default, new SerializationOptions { MaxMessageSize = 8192 })
        };

        foreach (var serializer in serializers)
        {
            for (var i = 0; i < 250; i++)
            {
                var length = rng.Next(1, 4097);
                var payload = new byte[length];
                rng.NextBytes(payload);

                try
                {
                    await serializer.DeserializeAsync<ChaosJsonNode>(payload, ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    await serializer.DeserializeAsync(payload, typeof(ChaosJsonNode), ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize<ChaosJsonNode>(payload.AsSpan());
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize(payload.AsSpan(), typeof(ChaosJsonNode));
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }
            }
        }
    }

    [Fact]
    public async Task JsonSerializers_AdversarialPayloadsAndDepthBombs_HandledSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var deepObject = string.Concat(Enumerable.Repeat("{\"child\":", 128)) + "{}" + new string('}', 128);
        var deepArray = new string('[', 512) + "0" + new string(']', 512);

        byte[][] syntaxAndDepthMalformed =
        [
            Encoding.UTF8.GetBytes(deepObject),
            Encoding.UTF8.GetBytes(deepArray),
            Encoding.UTF8.GetBytes("{\"name\":\"\\uD800\"}"),
            Encoding.UTF8.GetBytes("{\"name\":\"ok\"} trailing-garbage"),
            Encoding.UTF8.GetBytes("{\"name\":\"ok\"}{\"name\":\"smuggled\"}"),
            Encoding.UTF8.GetBytes("{\"count\":1e999999999}"),
            Encoding.UTF8.GetBytes("{\"name\":\"bad\\x20escape\"}")
        ];

        byte[][] invalidUtf8Payloads =
        [
            [0x7B, 0x22, 0x6E, 0x61, 0x6D, 0x65, 0x22, 0x3A, 0x22, 0xE2, 0x82, 0x22, 0x7D], // invalid UTF-8 sequence
            [0x7B, 0x22, 0x6E, 0x61, 0x6D, 0x65, 0x22, 0x3A, 0x22, 0xC0, 0xAF, 0x22, 0x7D]  // overlong UTF-8
        ];

        byte[][] trickyValidPayloads =
        [
            Encoding.UTF8.GetBytes("{\"name\":\"hello\\u0000world\"}"),
            Encoding.UTF8.GetBytes("{\"name\":\"ok\"}   \r\n\t"),
            Encoding.UTF8.GetBytes("{\"name\":\"first\",\"name\":\"second\"}"),
            Encoding.UTF8.GetBytes("{\"__proto__\":{\"isAdmin\":true},\"$type\":\"System.Diagnostics.Process\",\"constructor\":{},\"name\":\"safe\"}")
        ];

        var serializers = new[]
        {
            new JsonMessageSerializer(new SerializationOptions { MaxMessageSize = 16384 }),
            new JsonMessageSerializer(ChaosJsonContext.Default, new SerializationOptions { MaxMessageSize = 16384 })
        };

        foreach (var serializer in serializers)
        {
            // Syntax, depth, and overflow payloads must explicitly throw JsonException.
            foreach (var payload in syntaxAndDepthMalformed)
            {
                var asyncEx = await Record.ExceptionAsync(async () =>
                    await serializer.DeserializeAsync<ChaosJsonNode>(payload, ct));
                Assert.IsAssignableFrom<JsonException>(asyncEx);

                var spanEx = Record.Exception(() =>
                    serializer.Deserialize<ChaosJsonNode>(payload.AsSpan()));
                Assert.IsAssignableFrom<JsonException>(spanEx);
            }

            // Invalid/overlong UTF-8 payloads must throw JsonException or InvalidOperationException.
            foreach (var payload in invalidUtf8Payloads)
            {
                var asyncEx = await Record.ExceptionAsync(async () =>
                    await serializer.DeserializeAsync<ChaosJsonNode>(payload, ct));
                Assert.NotNull(asyncEx);
                Assert.True(asyncEx is JsonException or InvalidOperationException, $"Unexpected async exception: {asyncEx.GetType().FullName}");

                var spanEx = Record.Exception(() =>
                    serializer.Deserialize<ChaosJsonNode>(payload.AsSpan()));
                Assert.NotNull(spanEx);
                Assert.True(spanEx is JsonException or InvalidOperationException, $"Unexpected span exception: {spanEx.GetType().FullName}");
            }

            // Tricky valid JSON payloads must deserialize safely without unexpected exceptions.
            foreach (var payload in trickyValidPayloads)
            {
                var asyncNode = await serializer.DeserializeAsync<ChaosJsonNode>(payload, ct);
                Assert.NotNull(asyncNode);
                var spanNode = serializer.Deserialize<ChaosJsonNode>(payload.AsSpan());
                Assert.NotNull(spanNode);
            }
        }
    }

    [Fact]
    public async Task JsonSerializer_CompressedChaosAndTruncatedGZip_RejectedSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 11);
        var serializer = new JsonMessageSerializer(new SerializationOptions
        {
            EnableCompression = true,
            MaxMessageSize = 4096
        });

        var validJson = Encoding.UTF8.GetBytes("{\"Name\":\"chaos\",\"Count\":42}");
        var validGzip = CompressGZip(validJson);

        // Corrupting either GZip magic header byte (0x1F, 0x8B) must throw InvalidDataException.
        for (var i = 0; i < 2; i++)
        {
            var badHeader = (byte[])validGzip.Clone();
            badHeader[i] ^= 0xFF;
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await serializer.DeserializeAsync<ChaosJsonNode>(badHeader, ct));
        }

        // Truncate valid GZip at every single byte offset: .NET GZipStream may silently return 0 bytes
        // (header-only truncation) or intact plaintext (missing trailing CRC32/ISIZE footer), but must
        // never return a corrupted partial object or throw an unexpected exception.
        for (var len = 1; len < validGzip.Length; len++)
        {
            var truncated = validGzip[..len];
            try
            {
                var node = await serializer.DeserializeAsync<ChaosJsonNode>(truncated, ct);
                if (node is not null)
                {
                    Assert.Equal("chaos", node.Name);
                    Assert.Equal(42, node.Count);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or JsonException or InvalidOperationException) { }
        }

        // Flip every byte of valid GZip (header, deflate payload, CRC, ISIZE).
        for (var i = 0; i < validGzip.Length; i++)
        {
            var flipped = (byte[])validGzip.Clone();
            flipped[i] ^= 0xFF;
            try
            {
                await serializer.DeserializeAsync<ChaosJsonNode>(flipped, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or JsonException or InvalidOperationException) { }
        }

        // Random garbage fed directly to compressed serializer.
        for (var i = 0; i < 64; i++)
        {
            var garbage = new byte[rng.Next(1, 256)];
            rng.NextBytes(garbage);
            try
            {
                await serializer.DeserializeAsync<ChaosJsonNode>(garbage, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or JsonException or InvalidOperationException) { }
        }
    }
}
