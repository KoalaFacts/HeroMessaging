using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Serialization.Protobuf;
using ProtoBuf;
using ProtoBuf.Meta;
using Xunit;

namespace HeroMessaging.Serialization.Protobuf.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class DateTimeOffsetSerializerTests
{
    [ProtoContract]
    private sealed class TimestampedMessage : IMessage
    {
        [ProtoMember(1)]
        public Guid MessageId { get; set; }

        [ProtoMember(2)]
        public DateTimeOffset Timestamp { get; set; }

        [ProtoMember(3)]
        public string? CorrelationId { get; set; }

        [ProtoMember(4)]
        public string? CausationId { get; set; }

        public Dictionary<string, object>? Metadata { get; set; }
    }

    [ProtoContract]
    private struct LegacyDateTimeOffsetSurrogate
    {
        [ProtoMember(1)]
        public long UtcTicks { get; set; }

        [ProtoMember(2)]
        public short OffsetMinutes { get; set; }

        public static implicit operator LegacyDateTimeOffsetSurrogate(DateTimeOffset value)
        {
            return new()
            {
                UtcTicks = value.UtcTicks,
                OffsetMinutes = (short)value.Offset.TotalMinutes
            };
        }

        public static implicit operator DateTimeOffset(LegacyDateTimeOffsetSurrogate value)
        {
            return new DateTimeOffset(value.UtcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(value.OffsetMinutes));
        }
    }

    [ProtoContract]
    private sealed class LegacyPayload
    {
        [ProtoMember(1)]
        public DateTimeOffset Timestamp { get; set; }
    }

    public static TheoryData<DateTimeOffset> Values =>
    [
        new DateTimeOffset(0, TimeSpan.Zero),
        DateTimeOffset.MinValue,
        new DateTimeOffset(2027, 1, 2, 12, 34, 56, 789, TimeSpan.Zero),
        new DateTimeOffset(2027, 6, 15, 18, 04, 56, 123, TimeSpan.FromMinutes(330)),  // +05:30
        new DateTimeOffset(2027, 11, 20, 5, 30, 0, TimeSpan.FromHours(-7)),          // -07:00
        DateTimeOffset.MinValue,
        DateTimeOffset.MaxValue
    ];

    [Theory]
    [MemberData(nameof(Values))]
    public async Task ProtobufMessageSerializer_RoundTripsDateTimeOffsetValues(DateTimeOffset value)
    {
        var serializer = new ProtobufMessageSerializer();
        var original = new TimestampedMessage { MessageId = Guid.NewGuid(), Timestamp = value };

        var bytes = await serializer.SerializeAsync(original, TestContext.Current.CancellationToken);
        var roundTripped = await serializer.DeserializeAsync<TimestampedMessage>(bytes, TestContext.Current.CancellationToken);

        Assert.NotNull(roundTripped);
        Assert.Equal(original.MessageId, roundTripped.MessageId);
        Assert.Equal(value.UtcTicks, roundTripped.Timestamp.UtcTicks);
        Assert.Equal(value.Offset, roundTripped.Timestamp.Offset);
    }

    [Theory]
    [MemberData(nameof(Values))]
    public async Task TypedProtobufMessageSerializer_RoundTripsDateTimeOffsetValues(DateTimeOffset value)
    {
        var serializer = new TypedProtobufMessageSerializer();
        var original = new TimestampedMessage { MessageId = Guid.NewGuid(), Timestamp = value };

        var bytes = await serializer.SerializeAsync(original, TestContext.Current.CancellationToken);
        var roundTripped = await serializer.DeserializeAsync<TimestampedMessage>(bytes, TestContext.Current.CancellationToken);

        Assert.NotNull(roundTripped);
        Assert.Equal(original.MessageId, roundTripped.MessageId);
        Assert.Equal(value.UtcTicks, roundTripped.Timestamp.UtcTicks);
        Assert.Equal(value.Offset, roundTripped.Timestamp.Offset);
    }

    [Theory]
    [MemberData(nameof(Values))]
    public void DateTimeOffsetSerializer_MatchesLegacySurrogateWireFormat(DateTimeOffset value)
    {
        var legacyModel = RuntimeTypeModel.Create();
        legacyModel.Add(typeof(DateTimeOffset), false).SetSurrogate(typeof(LegacyDateTimeOffsetSurrogate));

        var newModel = RuntimeTypeModel.Create();
        newModel.Add(typeof(DateTimeOffset), false).SerializerType = typeof(DateTimeOffsetSerializer);

        var payload = new LegacyPayload { Timestamp = value };

        using var legacyStream = new MemoryStream();
        legacyModel.Serialize(legacyStream, payload);
        var legacyBytes = legacyStream.ToArray();

        using var newStream = new MemoryStream();
        newModel.Serialize(newStream, payload);
        var newBytes = newStream.ToArray();

        Assert.Equal(legacyBytes, newBytes);

        using var readBackLegacy = new MemoryStream(newBytes);
        var fromLegacy = legacyModel.Deserialize<LegacyPayload>(readBackLegacy);
        Assert.Equal(value.UtcTicks, fromLegacy.Timestamp.UtcTicks);
        Assert.Equal(value.Offset, fromLegacy.Timestamp.Offset);

        using var readBackNew = new MemoryStream(legacyBytes);
        var fromNew = newModel.Deserialize<LegacyPayload>(readBackNew);
        Assert.Equal(value.UtcTicks, fromNew.Timestamp.UtcTicks);
        Assert.Equal(value.Offset, fromNew.Timestamp.Offset);
    }
}
