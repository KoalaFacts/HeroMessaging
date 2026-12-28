using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using Xunit;

namespace HeroMessaging.Abstractions.Tests.Storage;

[Trait("Category", "Unit")]
public sealed class MessageTypeResolverTests
{
    [Fact]
    public void RegisteredMessageTypeResolver_ResolvesGenericAndTypeRegistrations()
    {
        var resolver = new RegisteredMessageTypeResolver()
            .Register<SampleMessage>("sample.v1", "legacy.sample")
            .Register(typeof(SecondaryMessage), "secondary.v1");

        Assert.Equal(typeof(SampleMessage), resolver.Resolve(typeof(SampleMessage).AssemblyQualifiedName!));
        Assert.Equal(typeof(SampleMessage), resolver.Resolve(typeof(SampleMessage).FullName!));
        Assert.Equal(typeof(SampleMessage), resolver.Resolve(nameof(SampleMessage)));
        Assert.Equal(typeof(SampleMessage), resolver.Resolve("sample.v1"));
        Assert.Equal(typeof(SampleMessage), resolver.Resolve("legacy.sample"));
        Assert.Equal(typeof(SecondaryMessage), resolver.Resolve("secondary.v1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Unknown.Message.Type")]
    public void RegisteredMessageTypeResolver_ReturnsNullForUnknownOrBlankNames(string typeName)
    {
        var resolver = new RegisteredMessageTypeResolver().Register<SampleMessage>();

        Assert.Null(resolver.Resolve(typeName));
    }

    [Fact]
    public void RegisteredMessageTypeResolver_ReturnsNullForNullName()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<SampleMessage>();

        Assert.Null(resolver.Resolve(null!));
    }

    [Fact]
    public void RegisteredMessageTypeResolver_RejectsNullOrNonMessageType()
    {
        var resolver = new RegisteredMessageTypeResolver();

        Assert.Throws<ArgumentNullException>(() => resolver.Register(null!));
        Assert.Throws<ArgumentException>(() => resolver.Register(typeof(string)));
    }

    [Fact]
    public void RegisteredMessageTypeResolver_Resolve_AllocatesZeroBytes()
    {
        var resolver = new RegisteredMessageTypeResolver().Register<SampleMessage>("sample.v1");
        var key = typeof(SampleMessage).AssemblyQualifiedName!;

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(typeof(SampleMessage), resolver.Resolve(key));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            if (!ReferenceEquals(typeof(SampleMessage), resolver.Resolve(key)))
            {
                throw new InvalidOperationException("Unexpected type resolved.");
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private sealed class SampleMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class SecondaryMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }
}
