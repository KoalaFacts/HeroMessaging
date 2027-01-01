using System.Text.Json.Serialization;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Handlers;
using HeroMessaging.Abstractions.Plugins;
using HeroMessaging.Abstractions.Serialization;
using HeroMessaging.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace HeroMessaging.AotSmoke;

public sealed record ProbeEvent : IEvent
{
    public Guid MessageId { get; init; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public Dictionary<string, object>? Metadata { get; init; }
    public int Value { get; init; }
}

public sealed class ProbeState
{
    public string? StoredId { get; set; }
    public int Calls { get; set; }
    public int Disposals { get; set; }
}

public sealed class ProbeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 10, 22, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan duration) => _now += duration;
}

public sealed class ProbeHandler(IBasicMessageStorage storage, ProbeState state) : IEventHandler<ProbeEvent>, IAsyncDisposable
{
    public async Task HandleAsync(ProbeEvent message, CancellationToken cancellationToken = default)
    {
        state.StoredId = await storage.StoreAsync(message, new MessageStorageOptions { Collection = "aot-probe" }, cancellationToken);
        state.Calls++;
    }

    public ValueTask DisposeAsync()
    {
        state.Disposals++;
        return ValueTask.CompletedTask;
    }
}

public sealed class ProbePlugin : IMessagingPlugin
{
    public string Name => "ProbePlugin";
    public void Configure(IServiceCollection services) { }
    public Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class ProbeRecordingSerializer : IMessageSerializer
{
    public Type? LastType { get; private set; }
    public string ContentType => "application/aot-probe";

    public ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default)
    {
        LastType = typeof(T);
        return new ValueTask<byte[]>([42]);
    }

    public int Serialize<T>(T message, Span<byte> destination) => throw new NotSupportedException();
    public bool TrySerialize<T>(T message, Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
    public int GetRequiredBufferSize<T>(T message) => throw new NotSupportedException();
    public ValueTask<T> DeserializeAsync<T>(byte[] data, CancellationToken cancellationToken = default) where T : class => throw new NotSupportedException();
    public T Deserialize<T>(ReadOnlySpan<byte> data) where T : class => throw new NotSupportedException();
    public ValueTask<object?> DeserializeAsync(byte[] data, Type messageType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? Deserialize(ReadOnlySpan<byte> data, Type messageType) => throw new NotSupportedException();
}

[JsonSerializable(typeof(ProbeEvent))]
internal sealed partial class AotProbeJsonContext : JsonSerializerContext
{
}
