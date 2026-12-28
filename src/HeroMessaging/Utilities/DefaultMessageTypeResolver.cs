using System.Collections.Concurrent;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Utilities;

/// <summary>
/// Default caching <see cref="IMessageTypeResolver"/> that checks an optional primary resolver before
/// falling back to <see cref="Type.GetType(string)"/>. Cached lookups allocate zero bytes.
/// </summary>
public sealed class DefaultMessageTypeResolver : IMessageTypeResolver
{
    private readonly IMessageTypeResolver? _primaryResolver;
    private readonly ConcurrentDictionary<string, Type?> _cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the shared singleton instance with no primary resolver.
    /// </summary>
    public static DefaultMessageTypeResolver Instance { get; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMessageTypeResolver"/> class.
    /// </summary>
    /// <param name="primaryResolver">
    /// Optional resolver consulted before falling back to <see cref="Type.GetType(string)"/>.
    /// </param>
    public DefaultMessageTypeResolver(IMessageTypeResolver? primaryResolver = null)
    {
        _primaryResolver = primaryResolver;
    }

    /// <inheritdoc />
    public Type? Resolve(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        if (_primaryResolver?.Resolve(typeName) is { } resolved)
        {
            return resolved;
        }

        return _cache.GetOrAdd(typeName, static name => Type.GetType(name));
    }
}
