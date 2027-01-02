using System.Collections.Concurrent;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;

namespace HeroMessaging.Utilities;

/// <summary>
/// Default caching <see cref="IMessageTypeResolver"/> that checks an optional primary resolver before
/// falling back to a configured fallback resolver (or <see cref="Type.GetType(string)"/> on JIT). Cached lookups allocate zero bytes.
/// </summary>
public sealed class DefaultMessageTypeResolver : IMessageTypeResolver
{
    private const int MaxCacheEntries = 4096;
    private readonly IMessageTypeResolver? _primaryResolver;
    private readonly Func<string, Type?>? _fallbackResolver;
    private readonly ConcurrentDictionary<string, Type?> _cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the shared singleton instance with no primary resolver, falling back to <see cref="Type.GetType(string)"/>.
    /// </summary>
    public static DefaultMessageTypeResolver Instance
    {
#if NET8_0_OR_GREATER
        [RequiresUnreferencedCode("Fallback resolution uses Type.GetType(string). Use RegisteredMessageTypeResolver or AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
        get
        {
            var existing = Volatile.Read(ref field);
            if (existing is not null)
            {
                return existing;
            }

            var created = new DefaultMessageTypeResolver();
            return Interlocked.CompareExchange(ref field, created, null) ?? created;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMessageTypeResolver"/> class that falls back to <see cref="Type.GetType(string)"/>.
    /// </summary>
    /// <param name="primaryResolver">
    /// Optional resolver consulted before falling back to <see cref="Type.GetType(string)"/>.
    /// </param>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback resolution uses Type.GetType(string). Use RegisteredMessageTypeResolver or AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    public DefaultMessageTypeResolver(IMessageTypeResolver? primaryResolver = null)
        : this(primaryResolver, ResolveByTypeName)
    {
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="DefaultMessageTypeResolver"/> using explicit primary and optional fallback resolvers.
    /// </summary>
    /// <param name="primaryResolver">Optional primary resolver consulted first.</param>
    /// <param name="fallbackResolver">Optional fallback resolver consulted on cache miss.</param>
    public DefaultMessageTypeResolver(IMessageTypeResolver? primaryResolver, Func<string, Type?>? fallbackResolver)
    {
        _primaryResolver = primaryResolver;
        _fallbackResolver = fallbackResolver;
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

        if (_fallbackResolver is null)
        {
            return null;
        }

        if (_cache.TryGetValue(typeName, out var cached))
        {
            return cached;
        }

        var fallbackResolved = _fallbackResolver(typeName);
        if (_cache.Count < MaxCacheEntries)
        {
            _cache.TryAdd(typeName, fallbackResolved);
        }

        return fallbackResolved;
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback resolution uses Type.GetType(string). Use RegisteredMessageTypeResolver or AddGeneratedMessageTypeResolver() for NativeAOT.")]
#endif
    private static Type? ResolveByTypeName(string typeName)
    {
        var type = Type.GetType(typeName);
        return type is not null && typeof(IMessage).IsAssignableFrom(type) ? type : null;
    }
}
