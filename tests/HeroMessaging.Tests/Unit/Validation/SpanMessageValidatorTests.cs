#if NET9_0_OR_GREATER
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Validation;
using Xunit;

namespace HeroMessaging.Tests.Unit.Validation;

[Trait("Category", "Unit")]
public sealed class SpanMessageValidatorTests
{
    [Fact]
    public void SpanMessageValidator_ValidMessage_PassesWithZeroAllocation()
    {
        var message = new TestMessage(Guid.NewGuid(), "corr-1");
        var validator = new SpanMessageValidator<TestMessage>(requireMessageId: true, requireCorrelationId: true);
        Span<string> errors = new string[validator.MaxErrors];

        // Warmup
        for (var i = 0; i < 100; i++)
        {
            _ = SpanValidatorRunner.Validate(message, ref validator, errors, out _);
        }

        var valid = true;
        var totalErrors = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            valid &= SpanValidatorRunner.Validate(message, ref validator, errors, out var count);
            totalErrors += count;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(valid);
        Assert.Equal(0, totalErrors);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void SpanMessageValidator_MissingFields_ReportsExpectedErrors()
    {
        var message = new TestMessage(Guid.Empty, "   ");
        var validator = new SpanMessageValidator<TestMessage>(requireMessageId: true, requireCorrelationId: true);
        Span<string> errors = new string[validator.MaxErrors];

        var isValid = SpanValidatorRunner.Validate(message, ref validator, errors, out var count);

        Assert.False(isValid);
        Assert.Equal(2, count);
        Assert.Equal("MessageId is required", errors[0]);
        Assert.Equal("CorrelationId is required", errors[1]);
    }

    [Fact]
    public void SpanMessageValidator_NullMessage_ReturnsError()
    {
        var validator = new SpanMessageValidator<TestMessage>(requireMessageId: true, requireCorrelationId: true);
        Span<string> errors = new string[validator.MaxErrors];

        var isValid = SpanValidatorRunner.Validate<TestMessage, SpanMessageValidator<TestMessage>>(null!, ref validator, errors, out var count);

        Assert.False(isValid);
        Assert.Equal(1, count);
        Assert.Equal("Message cannot be null", errors[0]);
    }

    [Fact]
    public void CompositeSpanValidator_AllowsRefStruct_ChainsValidatorsWithZeroAllocation()
    {
        var message = new TestMessage(Guid.NewGuid(), "corr-ok");
        var first = new SpanMessageValidator<TestMessage>(requireMessageId: true, requireCorrelationId: false);
        var second = new SpanMessageValidator<TestMessage>(requireMessageId: false, requireCorrelationId: true);
        var composite = new CompositeSpanValidator<TestMessage, SpanMessageValidator<TestMessage>, SpanMessageValidator<TestMessage>>(first, second);
        Span<string> errors = new string[composite.MaxErrors];

        for (var i = 0; i < 100; i++)
        {
            _ = SpanValidatorRunner.Validate(message, ref composite, errors, out _);
        }

        var valid = true;
        var totalErrors = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            valid &= SpanValidatorRunner.Validate(message, ref composite, errors, out var count);
            totalErrors += count;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(valid);
        Assert.Equal(0, totalErrors);
        Assert.Equal(0, allocated);
        Assert.Equal(6, composite.MaxErrors);
    }

    private sealed class TestMessage(Guid messageId, string? correlationId) : IMessage
    {
        public Guid MessageId { get; } = messageId;
        public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; } = correlationId;
        public string? CausationId { get; }
        public Dictionary<string, object>? Metadata { get; }
    }
}
#endif
