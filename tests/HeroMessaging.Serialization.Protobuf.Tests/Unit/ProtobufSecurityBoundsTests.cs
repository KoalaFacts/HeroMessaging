using System.IO.Compression;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Protobuf;
using ProtoBuf;
using Xunit;

namespace HeroMessaging.Serialization.Protobuf.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ProtobufSecurityBoundsTests
{
    [ProtoContract]
    public sealed class BoundedProtoPayload
    {
        [ProtoMember(1)]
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
    public async Task ProtobufSerializers_RejectGZipBombExceedingMaxMessageSize()
    {
        var ct = TestContext.Current.CancellationToken;
        var bomb = CreateGZipBomb(2 * 1024 * 1024);
        var options = new SerializationOptions
        {
            EnableCompression = true,
            MaxMessageSize = 1024
        };

        var plain = new ProtobufMessageSerializer(options);
        var typed = new TypedProtobufMessageSerializer(options);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await plain.DeserializeAsync<BoundedProtoPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await plain.DeserializeAsync(bomb, typeof(BoundedProtoPayload), ct));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await typed.DeserializeAsync<BoundedProtoPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await typed.DeserializeAsync(bomb, typeof(BoundedProtoPayload), ct));
    }

    [Fact]
    public async Task ProtobufSerializers_EnforceInboundMaxMessageSizeOnUncompressedData()
    {
        var ct = TestContext.Current.CancellationToken;
        var oversized = new byte[256];
        var options = new SerializationOptions { MaxMessageSize = 64 };
        var plain = new ProtobufMessageSerializer(options);
        var typed = new TypedProtobufMessageSerializer(options);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await plain.DeserializeAsync<BoundedProtoPayload>(oversized, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await plain.DeserializeAsync(oversized, typeof(BoundedProtoPayload), ct));
        Assert.Throws<InvalidOperationException>(() =>
            plain.Deserialize<BoundedProtoPayload>(oversized.AsSpan()));
        Assert.Throws<InvalidOperationException>(() =>
            plain.Deserialize(oversized.AsSpan(), typeof(BoundedProtoPayload)));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await typed.DeserializeAsync<BoundedProtoPayload>(oversized, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await typed.DeserializeAsync(oversized, typeof(BoundedProtoPayload), ct));
        Assert.Throws<InvalidOperationException>(() =>
            typed.Deserialize<BoundedProtoPayload>(oversized.AsSpan()));
        Assert.Throws<InvalidOperationException>(() =>
            typed.Deserialize(oversized.AsSpan(), typeof(BoundedProtoPayload)));
    }

    [Fact]
    public void ProtobufSerializers_SpanSerialize_EnforceMaxMessageSizeAndRoundTrip()
    {
        var payload = new BoundedProtoPayload { Text = "payload longer than sixteen bytes for protobuf bounds check" };
        var limitedOptions = new SerializationOptions { MaxMessageSize = 16 };
        var plainLimited = new ProtobufMessageSerializer(limitedOptions);
        var typedLimited = new TypedProtobufMessageSerializer(limitedOptions);
        var largeBuffer = new byte[512];

        Assert.Throws<InvalidOperationException>(() => plainLimited.Serialize(payload, largeBuffer));
        Assert.Throws<InvalidOperationException>(() => typedLimited.Serialize(payload, largeBuffer));

        var plain = new ProtobufMessageSerializer();
        var typed = new TypedProtobufMessageSerializer();
        var plainWritten = plain.Serialize(payload, largeBuffer);
        Assert.Equal(payload.Text, plain.Deserialize<BoundedProtoPayload>(largeBuffer.AsSpan(0, plainWritten)).Text);
        Assert.Equal(payload.Text, Assert.IsType<BoundedProtoPayload>(plain.Deserialize(largeBuffer.AsSpan(0, plainWritten), typeof(BoundedProtoPayload))).Text);

        var typedWritten = typed.Serialize(payload, largeBuffer);
        Assert.Equal(payload.Text, typed.Deserialize<BoundedProtoPayload>(largeBuffer.AsSpan(0, typedWritten)).Text);
        Assert.Equal(payload.Text, Assert.IsType<BoundedProtoPayload>(typed.Deserialize(largeBuffer.AsSpan(0, typedWritten), typeof(BoundedProtoPayload))).Text);

        var tiny = new byte[2];
        Assert.Throws<ArgumentException>(() => plain.Serialize(payload, tiny));
        Assert.Throws<ArgumentException>(() => typed.Serialize(payload, tiny));
    }
}
