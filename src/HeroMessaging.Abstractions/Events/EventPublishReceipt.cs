namespace HeroMessaging.Abstractions.Events;

/// <summary>
/// Immutable results of in-process delivery, in handler registration order.
/// This is not a durable or broker acknowledgement.
/// </summary>
public sealed class EventPublishReceipt
{
    private static readonly IReadOnlyList<EventHandlerReceipt> EmptyHandlers = Array.AsReadOnly(Array.Empty<EventHandlerReceipt>());

    /// <summary>Creates a snapshot of all handler delivery outcomes.</summary>
    /// <param name="messageId">The event identifier captured before publication.</param>
    /// <param name="handlers">Outcomes in handler registration order.</param>
    public EventPublishReceipt(Guid messageId, IEnumerable<EventHandlerReceipt> handlers)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(handlers);
#else
        if (handlers is null)
        {
            throw new ArgumentNullException(nameof(handlers));
        }
#endif
        MessageId = messageId;
        var snapshot = handlers is EventHandlerReceipt[] array
            ? (array.Length == 0 ? [] : (EventHandlerReceipt[])array.Clone())
            : [.. handlers];
        Handlers = snapshot.Length == 0 ? EmptyHandlers : Array.AsReadOnly(snapshot);
        Success = ComputeSuccess(snapshot);
    }

    internal EventPublishReceipt(Guid messageId, EventHandlerReceipt[] ownedSnapshot, bool takeOwnership)
    {
        _ = takeOwnership;
        MessageId = messageId;
        Handlers = ownedSnapshot.Length == 0 ? EmptyHandlers : Array.AsReadOnly(ownedSnapshot);
        Success = ComputeSuccess(ownedSnapshot);
    }

    internal EventPublishReceipt(Guid messageId, IReadOnlyList<EventHandlerReceipt> prebuiltHandlers, bool success)
    {
        MessageId = messageId;
        Handlers = prebuiltHandlers;
        Success = success;
    }

    private static bool ComputeSuccess(EventHandlerReceipt[] snapshot)
    {
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i].Status != EventHandlerStatus.Succeeded)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Gets the event identifier captured before publication.</summary>
    public Guid MessageId { get; }

    /// <summary>Gets the immutable handler outcomes in registration order.</summary>
    public IReadOnlyList<EventHandlerReceipt> Handlers { get; }

    /// <summary>
    /// Gets whether all handler deliveries succeeded. An empty handler list is a successful no-op,
    /// not evidence that any handler executed.
    /// </summary>
    public bool Success { get; }
}
