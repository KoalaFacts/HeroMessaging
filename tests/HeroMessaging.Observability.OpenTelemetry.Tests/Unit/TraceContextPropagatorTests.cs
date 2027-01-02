using HeroMessaging.Abstractions.Transport;
using HeroMessaging.Observability.OpenTelemetry;
using System.Diagnostics;
using Xunit;

namespace HeroMessaging.Observability.OpenTelemetry.Tests;

[Collection("OpenTelemetry instrumentation")]
public class TraceContextPropagatorTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Inject_WithActivity_AddsTraceParentHeader()
    {
        // Arrange
        using var activity = new Activity("test");
        activity.Start();
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.Inject(envelope, activity);

        // Assert
        Assert.True(result.HasHeader(TraceContextPropagator.TraceParentHeaderName));
        var traceParent = result.GetHeader<string>(TraceContextPropagator.TraceParentHeaderName);
        Assert.NotNull(traceParent);
        Assert.StartsWith("00-", traceParent); // W3C version 00
        Assert.Contains(activity.TraceId.ToString(), traceParent);
        Assert.Contains(activity.SpanId.ToString(), traceParent);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Inject_WithActivityAndTraceState_AddsTraceStateHeader()
    {
        // Arrange
        using var activity = new Activity("test");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = "vendor1=value1,vendor2=value2";
        activity.Start();
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.Inject(envelope, activity);

        // Assert
        Assert.True(result.HasHeader(TraceContextPropagator.TraceStateHeaderName));
        var traceState = result.GetHeader<string>(TraceContextPropagator.TraceStateHeaderName);
        Assert.Equal("vendor1=value1,vendor2=value2", traceState);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Inject_WithNullActivity_ReturnsOriginalEnvelope()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.Inject(envelope, null);

        // Assert
        Assert.Equal(envelope, result);
        Assert.False(result.HasHeader(TraceContextPropagator.TraceParentHeaderName));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Inject_WithCurrentActivity_UsesCurrentActivity()
    {
        // Arrange
        using var activity = new Activity("test");
        activity.Start();
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.InjectCurrent(envelope);

        // Assert
        Assert.True(result.HasHeader(TraceContextPropagator.TraceParentHeaderName));
        var traceParent = result.GetHeader<string>(TraceContextPropagator.TraceParentHeaderName);
        Assert.Contains(activity.TraceId.ToString(), traceParent);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void InjectCurrent_WithNoCurrentActivity_ReturnsOriginalEnvelope()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.InjectCurrent(envelope);

        // Assert
        Assert.Equal(envelope, result);
        Assert.False(result.HasHeader(TraceContextPropagator.TraceParentHeaderName));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithValidTraceParent_ReturnsActivityContext()
    {
        // Arrange
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var traceParent = $"00-{traceId}-{spanId}-01";
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, traceParent);

        // Act
        var context = TraceContextPropagator.Extract(envelope);

        // Assert
        Assert.NotEqual(default, context);
        Assert.Equal(traceId, context.TraceId);
        Assert.Equal(spanId, context.SpanId);
        Assert.True(context.IsRemote);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithTraceState_IncludesTraceState()
    {
        // Arrange
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var traceParent = $"00-{traceId}-{spanId}-01";
        var traceState = "vendor1=value1,vendor2=value2";
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, traceParent)
            .WithHeader(TraceContextPropagator.TraceStateHeaderName, traceState);

        // Act
        var context = TraceContextPropagator.Extract(envelope);

        // Assert
        Assert.NotEqual(default, context);
        Assert.Equal(traceState, context.TraceState);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithAmqpByteHeaders_RestoresTraceContext()
    {
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var traceParent = $"00-{traceId}-{spanId}-01";
        const string traceState = "vendor=value";
        var envelope = new TransportEnvelope("TestMessage", new byte[] { 1 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, System.Text.Encoding.UTF8.GetBytes(traceParent))
            .WithHeader(TraceContextPropagator.TraceStateHeaderName, System.Text.Encoding.UTF8.GetBytes(traceState));

        var context = TraceContextPropagator.Extract(envelope);

        Assert.Equal(traceId, context.TraceId);
        Assert.Equal(spanId, context.SpanId);
        Assert.Equal(traceState, context.TraceState);
        Assert.True(context.IsRemote);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithNoTraceParent_ReturnsDefaultContext()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var context = TraceContextPropagator.Extract(envelope);

        // Assert
        Assert.Equal(default, context);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithInvalidTraceParent_ReturnsDefaultContext()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "invalid-trace-parent");

        // Act
        var context = TraceContextPropagator.Extract(envelope);

        // Assert
        Assert.Equal(default, context);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_WithMalformedTraceParent_ReturnsDefaultContext()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "00-abc-def-01");

        // Act
        var context = TraceContextPropagator.Extract(envelope);

        // Assert
        Assert.Equal(default, context);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RoundTrip_InjectAndExtract_PreservesContext()
    {
        // Arrange
        using var originalActivity = new Activity("test");
        originalActivity.SetIdFormat(ActivityIdFormat.W3C);
        originalActivity.TraceStateString = "vendor=value";
        originalActivity.Start();

        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var injected = TraceContextPropagator.Inject(envelope, originalActivity);
        var extracted = TraceContextPropagator.Extract(injected);

        // Assert
        Assert.Equal(originalActivity.TraceId, extracted.TraceId);
        Assert.Equal(originalActivity.SpanId, extracted.SpanId);
        Assert.Equal(originalActivity.TraceStateString, extracted.TraceState);
        Assert.True(extracted.IsRemote);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryExtract_WithValidTraceParent_ReturnsTrue()
    {
        // Arrange
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var traceParent = $"00-{traceId}-{spanId}-01";
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, traceParent);

        // Act
        var result = TraceContextPropagator.TryExtract(envelope, out var context);

        // Assert
        Assert.True(result);
        Assert.NotEqual(default, context);
        Assert.Equal(traceId, context.TraceId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryExtract_WithNoTraceParent_ReturnsFalse()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 });

        // Act
        var result = TraceContextPropagator.TryExtract(envelope, out var context);

        // Assert
        Assert.False(result);
        Assert.Equal(default, context);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryExtract_WithInvalidTraceParent_ReturnsFalse()
    {
        // Arrange
        var envelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "invalid");

        // Act
        var result = TraceContextPropagator.TryExtract(envelope, out var context);

        // Assert
        Assert.False(result);
        Assert.Equal(default, context);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Extract_TraceParent_AvoidsSplitAndAllocatesMinimalBytes()
    {
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var traceParent = $"00-{traceId}-{spanId}-01";
        var validEnvelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, traceParent);

        var invalidFormatEnvelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "invalid-trace-parent");

        var invalidHexEnvelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "00-zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz-zzzzzzzzzzzzzzzz-01");

        var allZeroEnvelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, "00-00000000000000000000000000000000-0000000000000000-01");

        var uppercaseFlagsEnvelope = new TransportEnvelope(
            messageType: "TestMessage",
            body: new byte[] { 1, 2, 3 })
            .WithHeader(TraceContextPropagator.TraceParentHeaderName, $"00-{traceId}-{spanId}-0A");

        for (var i = 0; i < 100; i++)
        {
            _ = TraceContextPropagator.Extract(validEnvelope);
            _ = TraceContextPropagator.Extract(invalidFormatEnvelope);
            _ = TraceContextPropagator.Extract(invalidHexEnvelope);
            _ = TraceContextPropagator.Extract(allZeroEnvelope);
            _ = TraceContextPropagator.Extract(uppercaseFlagsEnvelope);
        }

        // Invalid / malformed / all-zero / uppercase-flags headers must short-circuit with zero allocations and no exceptions
        var invalidBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            _ = TraceContextPropagator.Extract(invalidFormatEnvelope);
            _ = TraceContextPropagator.Extract(invalidHexEnvelope);
            _ = TraceContextPropagator.Extract(allZeroEnvelope);
            _ = TraceContextPropagator.Extract(uppercaseFlagsEnvelope);
        }
        var invalidAllocated = GC.GetAllocatedBytesForCurrentThread() - invalidBefore;
        Assert.Equal(0, invalidAllocated);
        Assert.Equal(default, TraceContextPropagator.Extract(uppercaseFlagsEnvelope));

        // Valid traceparent: BCL ActivityTraceId/ActivitySpanId.CreateFromString allocates ~144 B/iter (88 B + 56 B)
        ActivityContext last = default;
        var validBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            last = TraceContextPropagator.Extract(validEnvelope);
        }
        var validAllocated = GC.GetAllocatedBytesForCurrentThread() - validBefore;

        Assert.True(validAllocated / 1000.0 <= 160.0, $"Expected <= 160 B/iter, got {validAllocated / 1000.0:F2} B/iter");
        Assert.Equal(traceId, last.TraceId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RecordMetrics_AllocateZeroBytes()
    {
        for (var i = 0; i < 100; i++)
        {
            HeroMessagingInstrumentation.RecordProcessingDuration("TestMessage", 1.2);
            HeroMessagingInstrumentation.RecordMessageSent("TestMessage", "orders", 64);
            TransportInstrumentation.RecordTransportOperation("inmemory", "send", "success");
            TransportInstrumentation.RecordTransportSendDuration("inmemory", "orders", "TestMessage", 1.2);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            HeroMessagingInstrumentation.RecordProcessingDuration("TestMessage", 1.2);
            HeroMessagingInstrumentation.RecordMessageSent("TestMessage", "orders", 64);
            TransportInstrumentation.RecordTransportOperation("inmemory", "send", "success");
            TransportInstrumentation.RecordTransportSendDuration("inmemory", "orders", "TestMessage", 1.2);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}
