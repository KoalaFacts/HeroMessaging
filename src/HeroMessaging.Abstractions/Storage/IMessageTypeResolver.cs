using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Messages;

namespace HeroMessaging.Abstractions.Storage;

/// <summary>
/// Resolves persisted message type names to CLR <see cref="Type"/> instances.
/// Register a <see cref="RegisteredMessageTypeResolver"/> for trim-safe and NativeAOT-compatible storage deserialization.
/// </summary>
public interface IMessageTypeResolver
{
    /// <summary>
    /// Resolves a stored message type name to its CLR type, or returns <see langword="null"/> if unknown.
    /// </summary>
    /// <param name="typeName">The persisted type name (such as assembly-qualified name, full name, simple name, or alias).</param>
    /// <returns>The resolved CLR type, or <see langword="null"/> when no matching type is known.</returns>
    Type? Resolve(string typeName);
}

/// <summary>
/// Explicit, thread-safe, zero-allocation <see cref="IMessageTypeResolver"/> backed by pre-registered message types.
/// Safe for trimming and NativeAOT because it never calls <see cref="Type.GetType(string)"/>.
/// </summary>
public sealed class RegisteredMessageTypeResolver : IMessageTypeResolver
{
    private readonly ConcurrentDictionary<string, Type> _types = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a message type by its assembly-qualified name, full name, simple name, and any explicit aliases.
    /// </summary>
    /// <typeparam name="TMessage">The message type implementing <see cref="IMessage"/>.</typeparam>
    /// <param name="aliases">Optional additional type names or legacy names that map to <typeparamref name="TMessage"/>.</param>
    /// <returns>This resolver instance for fluent chaining.</returns>
    public RegisteredMessageTypeResolver Register<TMessage>(params string[] aliases)
        where TMessage : IMessage =>
        Register(typeof(TMessage), aliases);

    /// <summary>
    /// Registers a message type by its assembly-qualified name, full name, simple name, and any explicit aliases.
    /// </summary>
    /// <param name="messageType">The message type implementing <see cref="IMessage"/>.</param>
    /// <param name="aliases">Optional additional type names or legacy names that map to <paramref name="messageType"/>.</param>
    /// <returns>This resolver instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="messageType"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="messageType"/> does not implement <see cref="IMessage"/>.</exception>
    public RegisteredMessageTypeResolver Register(Type messageType, params string[] aliases)
    {
        if (messageType is null)
        {
            throw new ArgumentNullException(nameof(messageType));
        }

        if (!typeof(IMessage).IsAssignableFrom(messageType))
        {
            throw new ArgumentException($"Type '{messageType.FullName}' must implement {nameof(IMessage)}.", nameof(messageType));
        }

        RegisterKey(messageType.AssemblyQualifiedName, messageType);
        RegisterKey(messageType.FullName, messageType);
        RegisterKey(messageType.Name, messageType);

        if (aliases is not null)
        {
            foreach (var alias in aliases)
            {
                RegisterKey(alias, messageType);
            }
        }

        return this;
    }

    /// <inheritdoc />
    public Type? Resolve(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        return _types.TryGetValue(typeName, out var type) ? type : null;
    }

    private void RegisterKey(string? key, Type messageType)
    {
        if (key is { Length: > 0 } && !string.IsNullOrWhiteSpace(key))
        {
            _types[key] = messageType;
        }
    }
}
