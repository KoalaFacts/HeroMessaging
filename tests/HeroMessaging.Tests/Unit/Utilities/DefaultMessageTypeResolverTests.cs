using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Xunit;

namespace HeroMessaging.Tests.Unit.Utilities;

[Trait("Category", "Unit")]
public sealed class DefaultMessageTypeResolverTests
{
    [Fact]
    public void Resolve_FindsAssemblyQualifiedName()
    {
        var resolved = DefaultMessageTypeResolver.Instance.Resolve(typeof(TestMessage).AssemblyQualifiedName!);

        Assert.Equal(typeof(TestMessage), resolved);
    }

    [Fact]
    public void Resolve_PrefersPrimaryResolverAndAliases()
    {
        var primary = new RegisteredMessageTypeResolver()
            .Register<TestMessage>("custom.alias");
        var resolver = new DefaultMessageTypeResolver(primary);

        Assert.Equal(typeof(TestMessage), resolver.Resolve("custom.alias"));
        Assert.Equal(typeof(OtherMessage), resolver.Resolve(typeof(OtherMessage).AssemblyQualifiedName!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NonExistent.Type, NonExistent.Assembly")]
    public void Resolve_ReturnsNullForUnknownOrBlankNames(string typeName)
    {
        Assert.Null(DefaultMessageTypeResolver.Instance.Resolve(typeName));
    }

    [Fact]
    public void Resolve_RejectsNonMessageTypesFromTypeGetTypeFallback()
    {
        var resolver = new DefaultMessageTypeResolver();

        Assert.Null(resolver.Resolve(typeof(string).AssemblyQualifiedName!));
        Assert.Null(resolver.Resolve(typeof(System.Diagnostics.Process).AssemblyQualifiedName!));
        Assert.Null(resolver.Resolve(typeof(object).AssemblyQualifiedName!));
        Assert.Equal(typeof(TestMessage), resolver.Resolve(typeof(TestMessage).AssemblyQualifiedName!));
    }

    [Fact]
    public void Resolve_BoundsCacheUnderUnknownTypeFlood()
    {
        var calls = 0;
        var resolver = new DefaultMessageTypeResolver(primaryResolver: null, fallbackResolver: _ =>
        {
            calls++;
            return null;
        });

        for (var i = 0; i < 4500; i++)
        {
            Assert.Null(resolver.Resolve($"Flood.Type{i}, Flood.Assembly"));
        }

        // First 4096 entries are cached; subsequent unique misses must not grow the cache unboundedly.
        var callsBeforeRepeat = calls;
        Assert.Null(resolver.Resolve("Flood.Type4499, Flood.Assembly"));
        Assert.Equal(callsBeforeRepeat + 1, calls);

        // Earlier cached entries still hit without re-invoking the fallback resolver.
        Assert.Null(resolver.Resolve("Flood.Type0, Flood.Assembly"));
        Assert.Equal(callsBeforeRepeat + 1, calls);
    }

    [Fact]
    public void Resolve_CachedLookup_AllocatesZeroBytes()
    {
        var resolver = new DefaultMessageTypeResolver();
        var key = typeof(TestMessage).AssemblyQualifiedName!;

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(typeof(TestMessage), resolver.Resolve(key));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            if (!ReferenceEquals(typeof(TestMessage), resolver.Resolve(key)))
            {
                throw new InvalidOperationException("Unexpected type resolved.");
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private sealed class TestMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }

    private sealed class OtherMessage : IMessage
    {
        public Guid MessageId { get; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UnixEpoch;
        public string? CorrelationId => null;
        public string? CausationId => null;
        public Dictionary<string, object>? Metadata => null;
    }
}
