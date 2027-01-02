using HeroMessaging.Abstractions.Messages;

namespace HeroMessaging.Abstractions.Serialization;

/// <summary>
/// Dispatches serialization of a concrete <see cref="IMessage"/> instance without runtime reflection.
/// Typically implemented by <c>AotMetadataGenerator</c> in <c>HeroMessaging.SourceGenerators</c>.
/// </summary>
public interface IMessageSerializationDispatcher
{
    /// <summary>
    /// Attempts to serialize <paramref name="message"/> using its concrete compile-time type.
    /// </summary>
    /// <param name="serializer">The serializer to invoke.</param>
    /// <param name="message">The message instance to serialize.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="result">When this method returns <see langword="true"/>, contains the pending serialized byte array task.</param>
    /// <returns><see langword="true"/> if the message's concrete type was dispatched; otherwise <see langword="false"/>.</returns>
    bool TrySerializeAsync(
        IMessageSerializer serializer,
        IMessage message,
        CancellationToken cancellationToken,
        out ValueTask<byte[]> result);
}
