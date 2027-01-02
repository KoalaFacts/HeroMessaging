using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using HeroMessaging.Abstractions.Security;

namespace HeroMessaging.Security.Authentication;

/// <summary>
/// Provides claims-based authentication for messages.
/// Thread-safe for concurrent registration and authentication operations.
/// API keys are hashed with a per-instance random HMAC-SHA256 pepper so plaintext keys are never retained in memory.
/// </summary>
public sealed class ClaimsAuthenticationProvider : IAuthenticationProvider
{
    private const int KeyDigestSize = 32;
    private const int MaxStackKeyBytes = 256;

    private static readonly Task<ClaimsPrincipal?> NullPrincipalTask = Task.FromResult<ClaimsPrincipal?>(null);

    private readonly byte[] _keyPepper;
    private readonly ConcurrentDictionary<KeyDigest, Task<ClaimsPrincipal?>> _apiKeys;

    /// <summary>
    /// Gets scheme.
    /// </summary>
    public string Scheme { get; }

    /// <summary>
    /// Creates a new claims authentication provider
    /// </summary>
    /// <param name="scheme">Authentication scheme name (e.g., "ApiKey", "Bearer")</param>
    public ClaimsAuthenticationProvider(string scheme = "ApiKey")
    {
        Scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));
        _keyPepper = new byte[KeyDigestSize];
        CryptoCompat.FillRandom(_keyPepper);
        _apiKeys = new ConcurrentDictionary<KeyDigest, Task<ClaimsPrincipal?>>();
    }

    /// <summary>
    /// Registers an API key with associated claims
    /// </summary>
    public void RegisterApiKey(string apiKey, ClaimsPrincipal principal)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty", nameof(apiKey));
        if (principal is null)
            throw new ArgumentNullException(nameof(principal));

        var digest = ComputeKeyDigest(apiKey);
        _apiKeys[digest] = Task.FromResult<ClaimsPrincipal?>(principal);
    }

    /// <summary>
    /// Registers an API key with a simple identity
    /// </summary>
    public void RegisterApiKey(string apiKey, string name, params ReadOnlySpan<Claim> claims)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty", nameof(apiKey));

        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Name cannot be empty", nameof(name));

        var identity = new ClaimsIdentity(claims.ToArray(), Scheme, ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Name, name));

        var principal = new ClaimsPrincipal(identity);
        var digest = ComputeKeyDigest(apiKey);
        _apiKeys[digest] = Task.FromResult<ClaimsPrincipal?>(principal);
    }

    /// <summary>
    /// Executes authenticate async.
    /// </summary>
    public Task<ClaimsPrincipal?> AuthenticateAsync(
        AuthenticationCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        if (credentials == null)
            throw new ArgumentNullException(nameof(credentials));

        if (!string.Equals(credentials.Scheme, Scheme, StringComparison.Ordinal))
            return NullPrincipalTask;

        if (string.IsNullOrWhiteSpace(credentials.Value))
            return NullPrincipalTask;

        var digest = ComputeKeyDigest(credentials.Value);
        return _apiKeys.TryGetValue(digest, out var principalTask)
            ? principalTask
            : NullPrincipalTask;
    }

    /// <summary>
    /// Executes validate token async.
    /// </summary>
    public Task<ClaimsPrincipal?> ValidateTokenAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return NullPrincipalTask;

        var digest = ComputeKeyDigest(token);
        return _apiKeys.TryGetValue(digest, out var principalTask)
            ? principalTask
            : NullPrincipalTask;
    }

    private KeyDigest ComputeKeyDigest(string apiKey)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(apiKey.Length);
        Span<byte> digest = stackalloc byte[KeyDigestSize];

        if (maxBytes <= MaxStackKeyBytes)
        {
            Span<byte> utf8Buffer = stackalloc byte[maxBytes];
            try
            {
#if NETSTANDARD2_0
                var encoded = Encoding.UTF8.GetBytes(apiKey);
                encoded.AsSpan().CopyTo(utf8Buffer);
                var written = encoded.Length;
                CryptoCompat.ZeroMemory(encoded);
#else
                var written = Encoding.UTF8.GetBytes(apiKey.AsSpan(), utf8Buffer);
#endif
                if (!CryptoCompat.TryComputeHmacSha256(_keyPepper, utf8Buffer[..written], digest, out var digestWritten)
                    || digestWritten != KeyDigestSize)
                {
                    throw new System.Security.Cryptography.CryptographicException("Failed to compute API key digest.");
                }
                return KeyDigest.FromBytes(digest);
            }
            finally
            {
                CryptoCompat.ZeroMemory(utf8Buffer);
                CryptoCompat.ZeroMemory(digest);
            }
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
#if NETSTANDARD2_0
            var encoded = Encoding.UTF8.GetBytes(apiKey);
            encoded.AsSpan().CopyTo(rented);
            var written = encoded.Length;
            CryptoCompat.ZeroMemory(encoded);
#else
            var written = Encoding.UTF8.GetBytes(apiKey.AsSpan(), rented);
#endif
            if (!CryptoCompat.TryComputeHmacSha256(_keyPepper, rented.AsSpan(0, written), digest, out var digestWritten)
                || digestWritten != KeyDigestSize)
            {
                throw new System.Security.Cryptography.CryptographicException("Failed to compute API key digest.");
            }
            return KeyDigest.FromBytes(digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            CryptoCompat.ZeroMemory(digest);
        }
    }

    private readonly struct KeyDigest : IEquatable<KeyDigest>
    {
        private readonly ulong _p0;
        private readonly ulong _p1;
        private readonly ulong _p2;
        private readonly ulong _p3;

        private KeyDigest(ulong p0, ulong p1, ulong p2, ulong p3)
        {
            _p0 = p0;
            _p1 = p1;
            _p2 = p2;
            _p3 = p3;
        }

        public static KeyDigest FromBytes(ReadOnlySpan<byte> bytes)
            => new(
                ReadUInt64LE(bytes, 0),
                ReadUInt64LE(bytes, 8),
                ReadUInt64LE(bytes, 16),
                ReadUInt64LE(bytes, 24));

        private static ulong ReadUInt64LE(ReadOnlySpan<byte> bytes, int offset)
            => bytes[offset]
               | ((ulong)bytes[offset + 1] << 8)
               | ((ulong)bytes[offset + 2] << 16)
               | ((ulong)bytes[offset + 3] << 24)
               | ((ulong)bytes[offset + 4] << 32)
               | ((ulong)bytes[offset + 5] << 40)
               | ((ulong)bytes[offset + 6] << 48)
               | ((ulong)bytes[offset + 7] << 56);

        public bool Equals(KeyDigest other)
        {
            var diff = (_p0 ^ other._p0) | (_p1 ^ other._p1) | (_p2 ^ other._p2) | (_p3 ^ other._p3);
            return diff == 0;
        }

        public override bool Equals(object? obj) => obj is KeyDigest other && Equals(other);

        public override int GetHashCode()
        {
#if NETSTANDARD2_0
            unchecked
            {
                var h = _p0 ^ _p1 ^ _p2 ^ _p3;
                return (int)(h ^ (h >> 32));
            }
#else
            return HashCode.Combine(_p0, _p1, _p2, _p3);
#endif
        }
    }
}
