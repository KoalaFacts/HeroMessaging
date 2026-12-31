using System.IO.Compression;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Protobuf;
using ProtoBuf;
using Xunit;

namespace HeroMessaging.Serialization.Protobuf.Tests.Unit;

/// <summary>
/// Deterministic seeded chaos/adversarial security tests for Protobuf serializers
/// including Base128 varint attacks and untrusted gadget type-name injection.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class ProtobufChaosSecurityTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    [ProtoContract]
    public sealed class ChaosProtoPayload
    {
        [ProtoMember(1)]
        public string Text { get; set; } = string.Empty;

        [ProtoMember(2)]
        public int Count { get; set; }
    }

    private static bool IsAllowedChaosException(Exception ex) =>
        ex is ProtoException
            or EndOfStreamException
            or InvalidOperationException
            or ArgumentException
            or OverflowException
            or InvalidDataException;

    private static byte[] BuildTypedFrame(string injectedTypeName, ChaosProtoPayload payload)
    {
        using var stream = new MemoryStream();
        Serializer.SerializeWithLengthPrefix(stream, injectedTypeName, PrefixStyle.Base128);
        Serializer.SerializeWithLengthPrefix(stream, payload, PrefixStyle.Base128);
        return stream.ToArray();
    }

    [Fact]
    public async Task ProtobufSerializers_SeededRandomBytes_NeverThrowUnexpectedExceptions()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 30);
        IMessageSerializer[] serializers =
        [
            new ProtobufMessageSerializer(new SerializationOptions { MaxMessageSize = 8192 }),
            new TypedProtobufMessageSerializer(new SerializationOptions { MaxMessageSize = 8192, IncludeTypeInformation = true }),
            new TypedProtobufMessageSerializer(new SerializationOptions { MaxMessageSize = 8192, IncludeTypeInformation = false })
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
                    await serializer.DeserializeAsync<ChaosProtoPayload>(payload, ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    await serializer.DeserializeAsync(payload, typeof(ChaosProtoPayload), ct);
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize<ChaosProtoPayload>(payload.AsSpan());
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }

                try
                {
                    serializer.Deserialize(payload.AsSpan(), typeof(ChaosProtoPayload));
                }
                catch (Exception ex) when (IsAllowedChaosException(ex)) { }
            }
        }
    }

    [Fact]
    public async Task ProtobufSerializers_HostileVarintsAndWireTypes_RejectedSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var overlongVarint = new byte[15];
        Array.Fill(overlongVarint, (byte)0x80);

        byte[][] hostilePayloads =
        [
            overlongVarint,
            [0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0x07], // length-delimited field claiming ~2GB
            [0xFF, 0xFF, 0xFF, 0xFF, 0x07],       // Base128 prefix claiming ~2GB
            [0x0E, 0x01, 0x02],                   // invalid wire type 6
            [0x0F, 0x01, 0x02],                   // invalid wire type 7
            [0x0B],                               // truncated start-group
            [0x08, 0x80]                          // truncated varint
        ];

        IMessageSerializer[] serializers =
        [
            new ProtobufMessageSerializer(new SerializationOptions { MaxMessageSize = 8192 }),
            new TypedProtobufMessageSerializer(new SerializationOptions { MaxMessageSize = 8192, IncludeTypeInformation = true })
        ];

        foreach (var serializer in serializers)
        {
            foreach (var payload in hostilePayloads)
            {
                var asyncEx = await Record.ExceptionAsync(async () =>
                    await serializer.DeserializeAsync<ChaosProtoPayload>(payload, ct));
                Assert.NotNull(asyncEx);
                Assert.True(IsAllowedChaosException(asyncEx), $"Unexpected async exception type: {asyncEx.GetType().FullName}");

                var spanEx = Record.Exception(() =>
                    serializer.Deserialize<ChaosProtoPayload>(payload.AsSpan()));
                Assert.NotNull(spanEx);
                Assert.True(IsAllowedChaosException(spanEx), $"Unexpected span exception type: {spanEx.GetType().FullName}");
            }
        }
    }

    [Fact]
    public async Task TypedProtobufSerializer_UntrustedGadgetTypeNames_NeverResolveOrInstantiate()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = ProtobufTypeRegistry.CreateDefault();
        var serializer = new TypedProtobufMessageSerializer(
            new SerializationOptions { IncludeTypeInformation = true, MaxMessageSize = 32768 },
            typeRegistry: registry);

        var safePayload = new ChaosProtoPayload { Text = "safe", Count = 7 };
        string[] hostileTypeNames =
        [
            "System.Diagnostics.Process, System.Diagnostics.Process",
            "System.Windows.Data.ObjectDataProvider, PresentationFramework",
            "System.IO.FileInfo, System.IO.FileSystem",
            "System.Type",
            "../../../etc/passwd",
            "HeroMessaging\0Injected",
            new string('T', 16384)
        ];

        foreach (var hostileName in hostileTypeNames)
        {
            Assert.Null(registry.TryResolve(hostileName));

            var frame = BuildTypedFrame(hostileName, safePayload);
            var asyncObj = await serializer.DeserializeAsync(frame, typeof(ChaosProtoPayload), ct);
            var parsedAsync = Assert.IsType<ChaosProtoPayload>(asyncObj);
            Assert.Equal("safe", parsedAsync.Text);
            Assert.Equal(7, parsedAsync.Count);

            var spanObj = serializer.Deserialize(frame.AsSpan(), typeof(ChaosProtoPayload));
            var parsedSpan = Assert.IsType<ChaosProtoPayload>(spanObj);
            Assert.Equal("safe", parsedSpan.Text);
            Assert.Equal(7, parsedSpan.Count);
        }
    }

    [Fact]
    public async Task ProtobufSerializers_CompressedGZipBomb_RejectedSafely()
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
            await new ProtobufMessageSerializer(options).DeserializeAsync<ChaosProtoPayload>(bomb, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new TypedProtobufMessageSerializer(options).DeserializeAsync<ChaosProtoPayload>(bomb, ct));
    }
}
