using System.IO.Compression;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.MessagePack;
using MessagePack;
using Xunit;

namespace HeroMessaging.Serialization.MessagePack.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class MessagePackSecurityBoundsTests
{
    [MessagePackObject]
    public sealed class BoundedPayload
    {
        [Key(0)]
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
    public async Task MessagePackSerializer_RejectsGZipBombExceedingMaxMessageSize()
    {
        var ct = TestContext.Current.CancellationToken;
        var bomb = CreateGZipBomb(2 * 1024 * 1024);
        Assert.True(bomb.Length < 10_000, "Sanity check: payload should compress dramatically.");

        var serializer = new MessagePackMessageSerializer(new SerializationOptions
        {
            EnableCompression = true,
            MaxMessageSize = 1024
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync<BoundedPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync(bomb, typeof(BoundedPayload), ct));
    }

    [Fact]
    public async Task ContractMessagePackSerializer_RejectsGZipBombExceedingMaxMessageSize()
    {
        var ct = TestContext.Current.CancellationToken;
        var bomb = CreateGZipBomb(2 * 1024 * 1024);
        var serializer = new ContractMessagePackSerializer(new SerializationOptions
        {
            EnableCompression = true,
            MaxMessageSize = 1024
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync<BoundedPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await serializer.DeserializeAsync(bomb, typeof(BoundedPayload), ct));
    }

    [Fact]
    public async Task BothSerializers_EnforceInboundMaxMessageSizeOnUncompressedData()
    {
        var ct = TestContext.Current.CancellationToken;
        var oversized = new byte[256];
        var options = new SerializationOptions { MaxMessageSize = 64 };
        var contractless = new MessagePackMessageSerializer(options);
        var contract = new ContractMessagePackSerializer(options);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await contractless.DeserializeAsync<BoundedPayload>(oversized, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await contractless.DeserializeAsync(oversized, typeof(BoundedPayload), ct));
        Assert.Throws<InvalidOperationException>(() =>
            contractless.Deserialize<BoundedPayload>(oversized.AsSpan()));
        Assert.Throws<InvalidOperationException>(() =>
            contractless.Deserialize(oversized.AsSpan(), typeof(BoundedPayload)));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await contract.DeserializeAsync<BoundedPayload>(oversized, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await contract.DeserializeAsync(oversized, typeof(BoundedPayload), ct));
        Assert.Throws<InvalidOperationException>(() =>
            contract.Deserialize<BoundedPayload>(oversized.AsSpan()));
        Assert.Throws<InvalidOperationException>(() =>
            contract.Deserialize(oversized.AsSpan(), typeof(BoundedPayload)));
    }
}
