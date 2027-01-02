using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Protobuf;
using ProtoBuf;
using Xunit;

namespace HeroMessaging.Serialization.Protobuf.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ProtobufSerializerFastPathTests
{
    [ProtoContract]
    public sealed class SampleProto
    {
        [ProtoMember(1)]
        public int Id { get; set; }

        [ProtoMember(2)]
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public async Task UncompressedProtobufSerializer_CompletesSynchronouslyAndTrySerializeHandlesBounds()
    {
        var serializer = new ProtobufMessageSerializer(new SerializationOptions { EnableCompression = false, MaxMessageSize = 64 });
        var payload = new SampleProto { Id = 42, Name = "proto" };

        var serializeTask = serializer.SerializeAsync(payload, TestContext.Current.CancellationToken);
        Assert.True(serializeTask.IsCompletedSuccessfully);
        var bytes = await serializeTask;

        var deserializeTask = serializer.DeserializeAsync<SampleProto>(bytes, TestContext.Current.CancellationToken);
        Assert.True(deserializeTask.IsCompletedSuccessfully);
        Assert.Equal(payload.Id, (await deserializeTask).Id);

        Span<byte> tiny = stackalloc byte[1];
        Assert.False(serializer.TrySerialize(payload, tiny, out var tinyWritten));
        Assert.Equal(0, tinyWritten);

        Span<byte> buffer = stackalloc byte[64];
        Assert.True(serializer.TrySerialize(payload, buffer, out var written));
        Assert.True(written > 0);
    }

    [Fact]
    public async Task UncompressedTypedProtobufSerializer_CompletesSynchronouslyAndTrySerializeHandlesBounds()
    {
        var registry = new ProtobufTypeRegistry().Register<SampleProto>();
        var serializer = new TypedProtobufMessageSerializer(
            new SerializationOptions { EnableCompression = false, IncludeTypeInformation = true, MaxMessageSize = 512 },
            typeRegistry: registry);
        var payload = new SampleProto { Id = 77, Name = "typed" };

        var serializeTask = serializer.SerializeAsync(payload, TestContext.Current.CancellationToken);
        Assert.True(serializeTask.IsCompletedSuccessfully);
        var bytes = await serializeTask;

        var deserializeTask = serializer.DeserializeAsync<SampleProto>(bytes, TestContext.Current.CancellationToken);
        Assert.True(deserializeTask.IsCompletedSuccessfully);
        Assert.Equal(payload.Name, (await deserializeTask).Name);

        Span<byte> tiny = stackalloc byte[4];
        Assert.False(serializer.TrySerialize(payload, tiny, out var tinyWritten));
        Assert.Equal(0, tinyWritten);

        Span<byte> buffer = stackalloc byte[512];
        Assert.True(serializer.TrySerialize(payload, buffer, out var written));
        Assert.True(written > 0);
    }
}
