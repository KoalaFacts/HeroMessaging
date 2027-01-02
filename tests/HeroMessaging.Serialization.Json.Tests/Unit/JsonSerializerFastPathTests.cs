using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace HeroMessaging.Serialization.Json.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class JsonSerializerFastPathTests
{
    public sealed record SamplePayload(int Id, string Name);

    public sealed class ThrowingPayload
    {
        public string Fail => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task UncompressedSerializeAndDeserializeAsync_CompleteSynchronously()
    {
        var serializer = new JsonMessageSerializer(new SerializationOptions { EnableCompression = false });
        var payload = new SamplePayload(42, "hero");

        var serializeTask = serializer.SerializeAsync(payload, TestContext.Current.CancellationToken);
        Assert.True(serializeTask.IsCompletedSuccessfully);
        var bytes = await serializeTask;

        var deserializeTask = serializer.DeserializeAsync<SamplePayload>(bytes, TestContext.Current.CancellationToken);
        Assert.True(deserializeTask.IsCompletedSuccessfully);
        Assert.Equal(payload, await deserializeTask);

        var untypedTask = serializer.DeserializeAsync(bytes, typeof(SamplePayload), TestContext.Current.CancellationToken);
        Assert.True(untypedTask.IsCompletedSuccessfully);
        Assert.Equal(payload, await untypedTask);
    }

    [Fact]
    public void TrySerialize_ReturnsFalseCleanlyOnUndersizedBufferOrMaxSize()
    {
        var serializer = new JsonMessageSerializer(new SerializationOptions { MaxMessageSize = 10 });
        var payload = new SamplePayload(12345, "exceeds-limit");
        Span<byte> small = stackalloc byte[4];

        Assert.False(serializer.TrySerialize(payload, small, out var smallWritten));
        Assert.Equal(0, smallWritten);

        Span<byte> big = stackalloc byte[256];
        Assert.False(serializer.TrySerialize(payload, big, out var maxWritten));
        Assert.Equal(0, maxWritten);

        var unrestricted = new JsonMessageSerializer();
        Assert.True(unrestricted.TrySerialize(payload, big, out var okWritten));
        Assert.True(okWritten > 0);
        Assert.Equal(payload, unrestricted.Deserialize<SamplePayload>(big[..okWritten]));
    }

    [Fact]
    public async Task CachedWriter_SurvivesExceptionAndParallelCalls()
    {
        var serializer = new JsonMessageSerializer(new SerializationOptions { EnableCompression = false });
        var valid = new SamplePayload(7, "after-error");

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await serializer.SerializeAsync(new ThrowingPayload(), TestContext.Current.CancellationToken));

        var afterError = serializer.SerializeAsync(valid, TestContext.Current.CancellationToken);
        Assert.True(afterError.IsCompletedSuccessfully);
        Assert.Equal(valid, serializer.Deserialize<SamplePayload>(await afterError));

        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            var item = new SamplePayload(i, $"msg-{i}");
            var task = serializer.SerializeAsync(item, TestContext.Current.CancellationToken);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Equal(item, serializer.Deserialize<SamplePayload>(await task));
        }));
    }
}
