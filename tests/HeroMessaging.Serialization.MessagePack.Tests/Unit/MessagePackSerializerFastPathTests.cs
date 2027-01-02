using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.MessagePack;
using MessagePack;
using Xunit;

namespace HeroMessaging.Serialization.MessagePack.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class MessagePackSerializerFastPathTests
{
    public sealed class PlainPayload
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class ContractPayload
    {
        [Key(0)]
        public int Id { get; set; }

        [Key(1)]
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public async Task UncompressedMessagePackSerializer_CompletesSynchronouslyAndTrySerializeHandlesBounds()
    {
        var serializer = new MessagePackMessageSerializer(new SerializationOptions { EnableCompression = false, MaxMessageSize = 64 });
        var payload = new PlainPayload { Id = 42, Name = "hero" };

        var serializeTask = serializer.SerializeAsync(payload, TestContext.Current.CancellationToken);
        Assert.True(serializeTask.IsCompletedSuccessfully);
        var bytes = await serializeTask;

        var deserializeTask = serializer.DeserializeAsync<PlainPayload>(bytes, TestContext.Current.CancellationToken);
        Assert.True(deserializeTask.IsCompletedSuccessfully);
        Assert.Equal(payload.Id, (await deserializeTask).Id);

        Span<byte> tiny = stackalloc byte[2];
        Assert.False(serializer.TrySerialize(payload, tiny, out var tinyWritten));
        Assert.Equal(0, tinyWritten);

        Span<byte> buffer = stackalloc byte[128];
        Assert.True(serializer.TrySerialize(payload, buffer, out var written));
        Assert.True(written > 0);
    }

    [Fact]
    public async Task UncompressedContractMessagePackSerializer_CompletesSynchronouslyAndTrySerializeHandlesBounds()
    {
        var serializer = new ContractMessagePackSerializer(new SerializationOptions { EnableCompression = false, MaxMessageSize = 64 });
        var payload = new ContractPayload { Id = 99, Name = "contract" };

        var serializeTask = serializer.SerializeAsync(payload, TestContext.Current.CancellationToken);
        Assert.True(serializeTask.IsCompletedSuccessfully);
        var bytes = await serializeTask;

        var deserializeTask = serializer.DeserializeAsync<ContractPayload>(bytes, TestContext.Current.CancellationToken);
        Assert.True(deserializeTask.IsCompletedSuccessfully);
        Assert.Equal(payload.Name, (await deserializeTask).Name);

        Span<byte> tiny = stackalloc byte[2];
        Assert.False(serializer.TrySerialize(payload, tiny, out var tinyWritten));
        Assert.Equal(0, tinyWritten);

        Span<byte> buffer = stackalloc byte[128];
        Assert.True(serializer.TrySerialize(payload, buffer, out var written));
        Assert.True(written > 0);
    }
}
