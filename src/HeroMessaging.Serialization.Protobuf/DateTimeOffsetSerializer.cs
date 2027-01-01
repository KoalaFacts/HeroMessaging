using ProtoBuf;
using ProtoBuf.Serializers;

namespace HeroMessaging.Serialization.Protobuf;

/// <summary>
/// AOT-compatible <see cref="ISerializer{T}"/> for <see cref="DateTimeOffset"/> preserving the exact
/// wire format of the previous <c>DateTimeOffsetSurrogate</c> (field 1: UTC ticks, field 2: offset minutes).
/// </summary>
internal sealed class DateTimeOffsetSerializer : ISerializer<DateTimeOffset>
{
    public SerializerFeatures Features => SerializerFeatures.CategoryMessage | SerializerFeatures.WireTypeString;

    public DateTimeOffset Read(ref ProtoReader.State state, DateTimeOffset value)
    {
        long utcTicks = 0;
        short offsetMinutes = 0;

        int field;
        while ((field = state.ReadFieldHeader()) > 0)
        {
            switch (field)
            {
                case 1:
                    utcTicks = state.ReadInt64();
                    break;
                case 2:
                    offsetMinutes = state.ReadInt16();
                    break;
                default:
                    state.SkipField();
                    break;
            }
        }

        return new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
    }

    public void Write(ref ProtoWriter.State state, DateTimeOffset value)
    {
        var utcTicks = value.UtcTicks;
        if (utcTicks != 0)
        {
            state.WriteFieldHeader(1, WireType.Varint);
            state.WriteInt64(utcTicks);
        }

        var offsetMinutes = (short)value.Offset.TotalMinutes;
        if (offsetMinutes != 0)
        {
            state.WriteFieldHeader(2, WireType.Varint);
            state.WriteInt16(offsetMinutes);
        }
    }
}
