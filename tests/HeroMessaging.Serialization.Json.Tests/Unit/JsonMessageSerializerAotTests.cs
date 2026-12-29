using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Serialization.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HeroMessaging.Serialization.Json.Tests.Unit;

internal sealed class AotOrderItem
{
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

internal sealed class AotOrderMessage : IMessage
{
    public Guid MessageId { get; set; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; set; }
    public string? CausationId { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public List<AotOrderItem> Items { get; set; } = [];
}

internal sealed class UnregisteredAotMessage
{
    public string Note { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(AotOrderMessage))]
[JsonSerializable(typeof(AotOrderItem))]
internal partial class AotTestJsonContext : JsonSerializerContext;

[Trait("Category", "Unit")]
public sealed class JsonMessageSerializerAotTests
{
    private static AotOrderMessage CreateSampleOrder() => new()
    {
        MessageId = Guid.NewGuid(),
        Timestamp = new DateTimeOffset(2026, 12, 30, 1, 0, 0, TimeSpan.Zero),
        CorrelationId = "corr-42",
        CustomerName = "Ada Lovelace",
        Items =
        [
            new AotOrderItem { Sku = "BOOK-01", Quantity = 2 },
            new AotOrderItem { Sku = "PEN-09", Quantity = 5 }
        ]
    };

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
    public async Task ContextConstructor_RoundTripsAllSyncAndAsyncOverloads()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new JsonMessageSerializer(AotTestJsonContext.Default);
        var original = CreateSampleOrder();

        var bytes = await serializer.SerializeAsync(original, ct);
        var asyncResult = await serializer.DeserializeAsync<AotOrderMessage>(bytes, ct);
        Assert.Equal(original.MessageId, asyncResult.MessageId);
        Assert.Equal(original.CustomerName, asyncResult.CustomerName);
        Assert.Equal(original.CorrelationId, asyncResult.CorrelationId);
        Assert.Equal(2, asyncResult.Items.Count);
        Assert.Equal("BOOK-01", asyncResult.Items[0].Sku);

        var untypedAsync = Assert.IsType<AotOrderMessage>(
            await serializer.DeserializeAsync(bytes, typeof(AotOrderMessage), ct));
        Assert.Equal(original.MessageId, untypedAsync.MessageId);

        var spanBuffer = new byte[1024];
        var written = serializer.Serialize(original, spanBuffer);
        var spanResult = serializer.Deserialize<AotOrderMessage>(spanBuffer.AsSpan(0, written));
        Assert.Equal(original.CustomerName, spanResult.CustomerName);

        var untypedSpan = Assert.IsType<AotOrderMessage>(
            serializer.Deserialize(spanBuffer.AsSpan(0, written), typeof(AotOrderMessage)));
        Assert.Equal(original.MessageId, untypedSpan.MessageId);

        var tryBuffer = new byte[1024];
        Assert.True(serializer.TrySerialize(original, tryBuffer, out var tryWritten));
        Assert.Equal(written, tryWritten);
    }

    [Fact]
    public async Task ContextConstructor_PolymorphicIMessage_PreservesConcreteProperties()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new JsonMessageSerializer(AotTestJsonContext.Default);
        var original = CreateSampleOrder();
        IMessage message = original;

        var asyncBytes = await serializer.SerializeAsync(message, ct);
        var roundTripAsync = await serializer.DeserializeAsync<AotOrderMessage>(asyncBytes, ct);
        Assert.Equal(original.MessageId, roundTripAsync.MessageId);
        Assert.Equal(original.CustomerName, roundTripAsync.CustomerName);
        Assert.Equal(2, roundTripAsync.Items.Count);

        var spanBuffer = new byte[1024];
        var written = serializer.Serialize(message, spanBuffer);
        var roundTripSpan = serializer.Deserialize<AotOrderMessage>(spanBuffer.AsSpan(0, written));
        Assert.Equal(original.MessageId, roundTripSpan.MessageId);
        Assert.Equal(original.CustomerName, roundTripSpan.CustomerName);
        Assert.Equal("PEN-09", roundTripSpan.Items[1].Sku);
    }

    [Fact]
    public async Task ContextConstructor_UnregisteredType_ThrowsNotSupportedException()
    {
        var ct = TestContext.Current.CancellationToken;
        var serializer = new JsonMessageSerializer(AotTestJsonContext.Default);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await serializer.SerializeAsync(new UnregisteredAotMessage { Note = "no-reflection" }, ct));
        Assert.Throws<NotSupportedException>(() =>
            serializer.Deserialize<UnregisteredAotMessage>("""{"note":"no-reflection"}"""u8));
    }

    [Fact]
    public async Task ContextConstructor_EnforcesCompressionAndMaxMessageSizeAndRejectsGZipBomb()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = CreateSampleOrder();

        var limited = new JsonMessageSerializer(
            AotTestJsonContext.Default,
            new SerializationOptions { MaxMessageSize = 16 });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await limited.SerializeAsync(original, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await limited.DeserializeAsync<AotOrderMessage>(new byte[64], ct));

        var compressed = new JsonMessageSerializer(
            AotTestJsonContext.Default,
            new SerializationOptions { EnableCompression = true, MaxMessageSize = 1024 });
        var compressedBytes = await compressed.SerializeAsync(original, ct);
        var decoded = await compressed.DeserializeAsync<AotOrderMessage>(compressedBytes, ct);
        Assert.Equal(original.CustomerName, decoded.CustomerName);

        var bomb = CreateGZipBomb(2 * 1024 * 1024);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await compressed.DeserializeAsync<AotOrderMessage>(bomb, ct));
    }

    [Fact]
    public async Task TypeInfoResolverConstructor_WithNullAndReadOnlyOptions_DoesNotMutateCallerOptions()
    {
        var ct = TestContext.Current.CancellationToken;
        IJsonTypeInfoResolver resolver = AotTestJsonContext.Default;

        var defaultSerializer = new JsonMessageSerializer(resolver);
        var order = CreateSampleOrder();
        var defaultBytes = await defaultSerializer.SerializeAsync(order, ct);
        var defaultRoundTrip = await defaultSerializer.DeserializeAsync<AotOrderMessage>(defaultBytes, ct);
        Assert.Equal(order.CustomerName, defaultRoundTrip.CustomerName);

        var readOnlyOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        readOnlyOptions.MakeReadOnly(populateMissingResolver: true);
        var originalResolver = readOnlyOptions.TypeInfoResolver;

        var customSerializer = new JsonMessageSerializer(resolver, jsonOptions: readOnlyOptions);
        var bytes = await customSerializer.SerializeAsync(order, ct);
        Assert.Contains("\n", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Same(originalResolver, readOnlyOptions.TypeInfoResolver);
        Assert.True(readOnlyOptions.IsReadOnly);
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await customSerializer.SerializeAsync(new UnregisteredAotMessage { Note = "must-use-custom-resolver" }, ct));
    }

    [Fact]
    public async Task ReflectionConstructor_WithMutableAndReadOnlyOptionsWithoutMutatingCaller_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var mutableOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        var serializer = new JsonMessageSerializer(jsonOptions: mutableOptions);
        var order = CreateSampleOrder();
        var bytes = await serializer.SerializeAsync(order, ct);
        var result = await serializer.DeserializeAsync<AotOrderMessage>(bytes, ct);

        Assert.Equal(order.CustomerName, result.CustomerName);
        Assert.Null(mutableOptions.TypeInfoResolver);
        Assert.False(mutableOptions.IsReadOnly);

        var readOnlyOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        readOnlyOptions.MakeReadOnly(populateMissingResolver: true);
        var readOnlySerializer = new JsonMessageSerializer(jsonOptions: readOnlyOptions);
        var indentedBytes = await readOnlySerializer.SerializeAsync(order, ct);
        Assert.Contains("\n", System.Text.Encoding.UTF8.GetString(indentedBytes));
        Assert.True(readOnlyOptions.IsReadOnly);
    }

    [Fact]
    public void Constructors_WithNullContextOrResolver_ThrowArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new JsonMessageSerializer((JsonSerializerContext)null!));
        Assert.Throws<ArgumentNullException>(() => new JsonMessageSerializer((IJsonTypeInfoResolver)null!));
    }

    [Fact]
    public async Task ServiceCollectionExtensions_AotOverloads_RegisterWorkingSerializerAndValidateNulls()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        Assert.Throws<ArgumentNullException>(() => services.AddHeroMessagingJsonSerializer((JsonSerializerContext)null!));
        Assert.Throws<ArgumentNullException>(() => services.AddHeroMessagingJsonSerializer((IJsonTypeInfoResolver)null!));

        services.AddHeroMessagingJsonSerializer(AotTestJsonContext.Default);
        await using (var provider = services.BuildServiceProvider())
        {
            var serializer = provider.GetRequiredService<IMessageSerializer>();
            var order = CreateSampleOrder();
            var bytes = await serializer.SerializeAsync(order, ct);
            Assert.Equal(order.MessageId, (await serializer.DeserializeAsync<AotOrderMessage>(bytes, ct)).MessageId);
        }

        var resolverServices = new ServiceCollection();
        resolverServices.AddHeroMessagingJsonSerializer((IJsonTypeInfoResolver)AotTestJsonContext.Default);
        await using (var provider = resolverServices.BuildServiceProvider())
        {
            var serializer = provider.GetRequiredService<IMessageSerializer>();
            var order = CreateSampleOrder();
            var bytes = await serializer.SerializeAsync(order, ct);
            Assert.Equal(order.CustomerName, (await serializer.DeserializeAsync<AotOrderMessage>(bytes, ct)).CustomerName);
        }
    }
}
