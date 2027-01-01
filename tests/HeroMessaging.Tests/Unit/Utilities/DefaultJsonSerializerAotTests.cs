#if NET8_0_OR_GREATER
using System.Buffers;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroMessaging.Utilities;
using Xunit;

namespace HeroMessaging.Tests.Unit.Utilities;

[Trait("Category", "Unit")]
public sealed class DefaultJsonSerializerAotTests
{
    public sealed class AotTestModel
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    [Fact]
    public void TypeInfoResolverConstructor_RoundTripsAndComputesByteCount()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager(), resolver);
        var original = new AotTestModel { Id = 7, Name = "AOT-Resolver" };
        var buffer = new ArrayBufferWriter<byte>();

        var json = serializer.SerializeToString(original);
        serializer.SerializeToBuffer(original, buffer);
        var byteCount = serializer.GetJsonByteCount(original);
        var roundTripped = serializer.DeserializeFromString<AotTestModel>(json);

        Assert.Equal(json, Encoding.UTF8.GetString(buffer.WrittenSpan));
        Assert.Equal(Encoding.UTF8.GetByteCount(json), byteCount);
        Assert.NotNull(roundTripped);
        Assert.Equal(original.Id, roundTripped.Id);
        Assert.Equal(original.Name, roundTripped.Name);
    }

    [Fact]
    public void JsonSerializerContextConstructor_RoundTripsAndComputesByteCount()
    {
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager(), AotTestJsonContext.Default);
        var original = new AotTestModel { Id = 99, Name = "AOT-Context" };
        var buffer = new ArrayBufferWriter<byte>();

        var json = serializer.SerializeToString(original);
        serializer.SerializeToBuffer(original, buffer);
        var byteCount = serializer.GetJsonByteCount(original);
        var roundTripped = serializer.DeserializeFromString<AotTestModel>(json);

        Assert.Equal(json, Encoding.UTF8.GetString(buffer.WrittenSpan));
        Assert.Equal(Encoding.UTF8.GetByteCount(json), byteCount);
        Assert.NotNull(roundTripped);
        Assert.Equal(original.Id, roundTripped.Id);
        Assert.Equal(original.Name, roundTripped.Name);
    }
}

[JsonSerializable(typeof(DefaultJsonSerializerAotTests.AotTestModel))]
internal sealed partial class AotTestJsonContext : JsonSerializerContext
{
}
#endif
