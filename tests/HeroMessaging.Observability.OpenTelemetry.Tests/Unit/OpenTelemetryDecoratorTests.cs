using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Observability.OpenTelemetry;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.Diagnostics;
using System.Threading.Tasks.Sources;
using Xunit;

namespace HeroMessaging.Observability.OpenTelemetry.Tests;

[Collection("OpenTelemetry instrumentation")]
public class OpenTelemetryDecoratorTests : IDisposable
{
    private readonly Mock<IMessageProcessor> _innerProcessor;
    private readonly ActivityListener _activityListener;
    private readonly List<Activity> _activities;
    private readonly FakeTimeProvider _fakeTimeProvider;

    public OpenTelemetryDecoratorTests()
    {
        _innerProcessor = new Mock<IMessageProcessor>();
        _activities = [];
        _fakeTimeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);

        // Set up activity listener to capture activities
        _activityListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == HeroMessagingInstrumentation.ActivitySourceName,
            Sample = SampleAllData,
            ActivityStarted = activity => _activities.Add(activity)
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    private static ActivitySamplingResult SampleAllData(ref ActivityCreationOptions<ActivityContext> options) =>
        ActivitySamplingResult.AllDataAndRecorded;

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_SuccessfulProcessing_CreatesActivityWithCorrectTags()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var expectedResult = ProcessingResult.Successful();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        var result = await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.Success);
        Assert.Single(_activities);

        var activity = _activities[0];
        Assert.Equal("HeroMessaging.Process", activity.OperationName);
        Assert.Equal(ActivityKind.Internal, activity.Kind);
        Assert.Equal("heromessaging", activity.GetTagItem("messaging.system"));
        Assert.Equal("TestComponent", activity.GetTagItem("messaging.processor"));
        Assert.Equal(message.MessageId.ToString(), activity.GetTagItem("messaging.message_id"));
        Assert.Equal("TestMessage", activity.GetTagItem("messaging.message_type"));
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_FailedProcessing_SetsActivityStatusToError()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var exception = new InvalidOperationException("Test failure");
        var expectedResult = ProcessingResult.Failed(exception, "Processing failed");

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        var result = await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.Success);
        Assert.Single(_activities);

        var activity = _activities[0];
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        Assert.Contains("Test failure", activity.StatusDescription ?? "");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_ExceptionThrown_SetsActivityStatusToErrorAndRethrows()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var exception = new InvalidOperationException("Test exception");

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            decorator.ProcessAsync(message, context, cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Single(_activities);
        var activity = _activities[0];
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        Assert.Contains("Test exception", activity.StatusDescription ?? "");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithMessageMetadata_IncludesMetadataAsTags()
    {
        // Arrange
        var metadata = new Dictionary<string, object>
        {
            ["correlation_id"] = "test-correlation",
            ["tenant_id"] = "tenant-123"
        };
        var message = new TestMessage
        {
            MessageId = Guid.NewGuid(),
            Metadata = metadata
        };
        var context = new ProcessingContext("TestComponent");
        var expectedResult = ProcessingResult.Successful();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        var activity = _activities[0];
        Assert.Equal("test-correlation", activity.GetTagItem("messaging.metadata.correlation_id"));
        Assert.Equal("tenant-123", activity.GetTagItem("messaging.metadata.tenant_id"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithParentActivity_CreatesChildActivity()
    {
        // Arrange
        using var parentActivity = new Activity("ParentOperation").Start();
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var expectedResult = ProcessingResult.Successful();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        var activity = _activities[0];
        Assert.Equal(parentActivity?.Context.TraceId, activity.Context.TraceId);
        Assert.Equal(parentActivity?.Context.SpanId, activity.ParentSpanId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProcessAsync_NullInnerProcessor_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => new OpenTelemetryDecorator(null!, _fakeTimeProvider));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_RecordsProcessingDurationMetric()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var expectedResult = ProcessingResult.Successful();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        var result = await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.Success);
        // Note: Actual metric validation would require a meter provider with an exporter
        // This test ensures the code path executes without errors
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithRetry_IncludesRetryCountInTags()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent").WithRetry(3);
        var expectedResult = ProcessingResult.Successful();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResult);

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act
        await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        // Assert
        var activity = _activities[0];
        Assert.Equal("3", activity.GetTagItem("messaging.retry_count")?.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_CancellationRequested_PropagatesCancellation()
    {
        // Arrange
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var cts = new CancellationTokenSource();
        cts.Cancel();

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            decorator.ProcessAsync(message, context, cts.Token).AsTask());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_AsyncCompletion_RestoresCallerActivityCurrent()
    {
        using var root = new Activity("root").Start();
        var tcs = new TaskCompletionSource<ProcessingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");

        _innerProcessor
            .Setup(x => x.ProcessAsync(message, context, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<ProcessingResult>(tcs.Task));

        var decorator = new OpenTelemetryDecorator(_innerProcessor.Object, _fakeTimeProvider);
        var pending = decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        Assert.Same(root, Activity.Current);
        tcs.SetResult(ProcessingResult.Successful());
        Assert.True((await pending).Success);
        Assert.Same(root, Activity.Current);
        Assert.False(Activity.Current!.IsStopped);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_PooledValueTaskSourceSyncSuccess_IsConsumedOnce()
    {
        using var root = new Activity("root").Start();
        var message = new TestMessage { MessageId = Guid.NewGuid() };
        var context = new ProcessingContext("TestComponent");
        var inner = new SingleUseValueTaskProcessor();
        var decorator = new OpenTelemetryDecorator(inner, _fakeTimeProvider);

        var result = await decorator.ProcessAsync(message, context, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(1, inner.GetResultCalls);
        Assert.Same(root, Activity.Current);
    }

    private sealed class SingleUseValueTaskProcessor : IMessageProcessor, IValueTaskSource<ProcessingResult>
    {
        private bool _consumed;
        public int GetResultCalls { get; private set; }

        public ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
        {
            _consumed = false;
            return new ValueTask<ProcessingResult>(this, token: 1);
        }

        public ProcessingResult GetResult(short token)
        {
            if (_consumed || token != 1) throw new InvalidOperationException("IValueTaskSource double-consumed!");
            _consumed = true;
            GetResultCalls++;
            return ProcessingResult.Successful();
        }

        public ValueTaskSourceStatus GetStatus(short token) => token == 1 ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => continuation(state);
    }

    public void Dispose()
    {
        _activityListener?.Dispose();
        foreach (var activity in _activities)
        {
            activity?.Dispose();
        }
    }

    private class TestMessage : IMessage
    {
        public Guid MessageId { get; set; }
        public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
    }
}
