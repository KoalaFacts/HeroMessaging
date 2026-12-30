using System.IO.Compression;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.MessagePack;
using MessagePack;
using Xunit;

namespace HeroMessaging.Serialization.MessagePack.Tests.Unit;

/// <summary>
/// Deterministic seeded chaos/adversarial security tests for MessagePack serializers.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class MessagePackChaosSecurityTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    [MessagePackObject]
    public sealed class ChaosContractPayload
    {
        [Key(0)]
        public string Text { get; set; } = string.Empty;

        [Key(1)]
        public int Count { get; set; }
    }

    private static bool IsAllowedChaosException(Exception ex) =>
        ex is MessagePackSerializationException or InvalidOperationException or ArgumentException or InvalidDataException or EndOfStreamException;

    [Fact]
    public async Task MessagePackSerializers_SeededRandomBytes_NeverThrowUnexpectedExceptions()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 20);
        var options = new SerializationOptions { MaxMessageSize = 8192 };
        IMessageSerializer[] serializers =
        [
            new MessagePackMessageSerializer(options),
            new ContractMessagePackSerializer(options)
        ];

        foreach (var serializer in serializers)
        {
            for (var i = 0; i < 250; i++)
            {
                var length = rng.Next(1, 4097);
                var payload = new byte[length];
                rng.NextBytes(payload);

                try
                {
                    await serializer.DeserializeAsync<ChaosContractPayload>(payload, ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    await serializer.DeserializeAsync(payload, typeof(ChaosContractPayload), ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize<ChaosContractPayload>(payload.AsSpan());
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize(payload.AsSpan(), typeof(ChaosContractPayload));
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }
            }
        }
    }

    [Fact]
    public async Task MessagePackSerializers_HostileLengthHeadersAndDepthBombs_RejectedWithoutOom()
    {
        var ct = TestContext.Current.CancellationToken;
        var deepArray = new byte[257];
        Array.Fill(deepArray, (byte)0x91, 0, 256); // 256 nested fixarray(1)
        deepArray[256] = 0x00;

        var deepMap = new byte[513];
        for (var i = 0; i < 256; i++)
        {
            deepMap[i * 2] = 0x81;     // fixmap(1)
            deepMap[i * 2 + 1] = 0x00; // key 0
        }
        deepMap[512] = 0x00;

        byte[][] hostilePayloads =
        [
            [0xDB, 0x7F, 0xFF, 0xFF, 0xFF], // str32 claiming 2GB
            [0xC6, 0x7F, 0xFF, 0xFF, 0xFF], // bin32 claiming 2GB
            [0xDD, 0x7F, 0xFF, 0xFF, 0xFF], // array32 claiming 2B elements
            [0xDF, 0x7F, 0xFF, 0xFF, 0xFF], // map32 claiming 2B entries
            [0xC9, 0x7F, 0xFF, 0xFF, 0xFF, 0x01], // ext32 claiming 2GB
            [0xC7, 0x05, 0x62, 0x01, 0x02, 0x03], // corrupted LZ4 ext98 block
            [0xC7, 0x05, 0x63, 0x91, 0xFF, 0xFF], // corrupted LZ4 ext99 block array
            deepArray,
            deepMap
        ];

        var options = new SerializationOptions { MaxMessageSize = 8192 };
        IMessageSerializer[] serializers =
        [
            new MessagePackMessageSerializer(options),
            new ContractMessagePackSerializer(options)
        ];

        foreach (var serializer in serializers)
        {
            foreach (var payload in hostilePayloads)
            {
                var asyncEx = await Record.ExceptionAsync(async () =>
                    await serializer.DeserializeAsync<ChaosContractPayload>(payload, ct));
                Assert.NotNull(asyncEx);
                Assert.True(IsAllowedChaosException(asyncEx), $"Unexpected async exception type: {asyncEx.GetType().FullName}");

                var ex = Record.Exception(() => serializer.Deserialize<ChaosContractPayload>(payload.AsSpan()));
                Assert.NotNull(ex);
                Assert.True(IsAllowedChaosException(ex), $"Unexpected exception type: {ex.GetType().FullName}");
            }
        }
    }

    [Fact]
    public async Task MessagePackSerializers_CompressedGZipBomb_RejectedSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var raw = new byte[512 * 1024];
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        var bomb = output.ToArray();
        var options = new SerializationOptions { EnableCompression = true, MaxMessageSize = 1024 };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new MessagePackMessageSerializer(options).DeserializeAsync<ChaosContractPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ContractMessagePackSerializer(options).DeserializeAsync<ChaosContractPayload>(bomb, ct));
    }
}
