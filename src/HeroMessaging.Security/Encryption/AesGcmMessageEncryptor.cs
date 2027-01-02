#if !NETSTANDARD2_0
using System.Collections.Concurrent;
#endif
using System.Security.Cryptography;
using HeroMessaging.Abstractions.Security;

namespace HeroMessaging.Security.Encryption;

/// <summary>
/// Provides AES-256-GCM authenticated encryption for messages.
/// SECURITY: Implements IDisposable to securely clear key material from memory.
/// </summary>
public sealed class AesGcmMessageEncryptor : IMessageEncryptor, IDisposable
{
    private const int KeySize = 32; // 256 bits
    private const int NonceSize = 12; // 96 bits (recommended for GCM)
    private const int TagSizeValue = 16; // 128 bits

    private readonly byte[] _key;
    private readonly string? _keyId;
    private int _disposed;
#if !NETSTANDARD2_0
#if NET9_0_OR_GREATER
    private readonly Lock _disposeLock = new();
#else
    private readonly object _disposeLock = new();
#endif
    private AesGcm? _fastAes;
    private readonly ConcurrentBag<AesGcm> _aesPool = [];
    private int _pooledCount;
    private readonly int _maxPooledInstances = Math.Max(4, Environment.ProcessorCount * 2);
#endif
    /// <summary>
    /// Gets algorithm.
    /// </summary>

    public string Algorithm => "AES-256-GCM";
    /// <summary>
    /// Gets ivsize.
    /// </summary>
    public int IVSize => NonceSize;
    /// <summary>
    /// Gets tag size.
    /// </summary>
    public int TagSize => TagSizeValue;

    /// <summary>
    /// Creates a new AES-GCM encryptor with the specified key
    /// </summary>
    /// <param name="key">The 256-bit encryption key</param>
    /// <param name="keyId">Optional key identifier for key rotation</param>
    public AesGcmMessageEncryptor(byte[] key, string? keyId = null)
    {
        if (key == null)
            throw new ArgumentNullException(nameof(key));

        if (key.Length != KeySize)
            throw new ArgumentException($"Key must be {KeySize} bytes ({KeySize * 8} bits)", nameof(key));

        _key = new byte[key.Length];
        Array.Copy(key, _key, key.Length);
        _keyId = keyId;
#if !NETSTANDARD2_0
        _fastAes = CreateAesGcmInstance();
#endif
    }

    /// <summary>
    /// Creates a new AES-GCM encryptor by generating a random key.
    /// SECURITY: The generated key is zeroed from memory after being copied to the encryptor.
    /// </summary>
    public static AesGcmMessageEncryptor CreateWithRandomKey(string? keyId = null)
    {
        var key = new byte[KeySize];
        try
        {
            CryptoCompat.FillRandom(key);
            return new AesGcmMessageEncryptor(key, keyId);
        }
        finally
        {
            CryptoCompat.ZeroMemory(key);
        }
    }
    /// <summary>
    /// Executes encrypt async.
    /// </summary>

    public Task<EncryptedData> EncryptAsync(
        byte[] plaintext,
        SecurityContext context,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (plaintext == null)
            throw new ArgumentNullException(nameof(plaintext));

        try
        {
            // Generate a random nonce (IV)
            var nonce = new byte[NonceSize];
            CryptoCompat.FillRandom(nonce);

            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagSize];

#if NETSTANDARD2_0
            CryptoCompat.EncryptAesGcm(_key, TagSize, nonce, plaintext, ciphertext, tag);
#else
            var aes = RentAesGcm();
            try
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag);
            }
            finally
            {
                ReturnAesGcm(aes);
            }
#endif

            var encryptedData = new EncryptedData(
                ciphertext,
                nonce,
                Algorithm,
                tag,
                _keyId);

            return Task.FromResult(encryptedData);
        }
        catch (CryptographicException ex)
        {
            throw new EncryptionException("Failed to encrypt message", ex);
        }
    }
    /// <summary>
    /// Executes decrypt async.
    /// </summary>

    public Task<byte[]> DecryptAsync(
        EncryptedData encryptedData,
        SecurityContext context,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (encryptedData == null)
            throw new ArgumentNullException(nameof(encryptedData));

        if (encryptedData.Algorithm != Algorithm)
            throw new EncryptionException($"Unsupported algorithm: {encryptedData.Algorithm}. Expected: {Algorithm}");

        if (encryptedData.InitializationVector == null || encryptedData.InitializationVector.Length != NonceSize)
            throw new EncryptionException($"Invalid initialization vector length. Expected: {NonceSize} bytes");

        if (encryptedData.AuthenticationTag == null)
            throw new EncryptionException("Authentication tag is required for AES-GCM decryption");

        if (encryptedData.AuthenticationTag.Length != TagSize)
            throw new EncryptionException($"Invalid authentication tag length. Expected: {TagSize} bytes");

        try
        {
            var plaintext = new byte[encryptedData.Ciphertext.Length];

#if NETSTANDARD2_0
            CryptoCompat.DecryptAesGcm(
                _key,
                TagSize,
                encryptedData.InitializationVector,
                encryptedData.Ciphertext,
                encryptedData.AuthenticationTag,
                plaintext);
#else
            var aes = RentAesGcm();
            try
            {
                aes.Decrypt(
                    encryptedData.InitializationVector,
                    encryptedData.Ciphertext,
                    encryptedData.AuthenticationTag,
                    plaintext);
            }
            finally
            {
                ReturnAesGcm(aes);
            }
#endif

            return Task.FromResult(plaintext);
        }
        catch (CryptographicException ex)
        {
            throw new EncryptionException("Failed to decrypt message. The message may have been tampered with.", ex);
        }
    }
    /// <summary>
    /// Executes encrypt.
    /// </summary>

    public int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> iv, Span<byte> tag, SecurityContext context)
    {
        ThrowIfDisposed();
        if (ciphertext.Length < plaintext.Length)
            throw new ArgumentException("Ciphertext buffer must be at least as large as plaintext", nameof(ciphertext));

        if (iv.Length < NonceSize)
            throw new ArgumentException($"IV buffer must be at least {NonceSize} bytes", nameof(iv));

        if (tag.Length < TagSize)
            throw new ArgumentException($"Tag buffer must be at least {TagSize} bytes", nameof(tag));

        try
        {
            // Generate random nonce
            CryptoCompat.FillRandom(iv[..NonceSize]);

#if NETSTANDARD2_0
            CryptoCompat.EncryptAesGcm(_key, TagSize, iv[..NonceSize], plaintext, ciphertext[..plaintext.Length], tag[..TagSize]);
#else
            var aes = RentAesGcm();
            try
            {
                aes.Encrypt(iv[..NonceSize], plaintext, ciphertext[..plaintext.Length], tag[..TagSize]);
            }
            finally
            {
                ReturnAesGcm(aes);
            }
#endif

            return plaintext.Length;
        }
        catch (CryptographicException ex)
        {
            throw new EncryptionException("Failed to encrypt message", ex);
        }
    }
    /// <summary>
    /// Executes try encrypt.
    /// </summary>

    public bool TryEncrypt(ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> iv, Span<byte> tag, SecurityContext context, out int bytesWritten)
    {
        if (Volatile.Read(ref _disposed) != 0
            || ciphertext.Length < plaintext.Length
            || iv.Length < NonceSize
            || tag.Length < TagSize)
        {
            bytesWritten = 0;
            return false;
        }

        try
        {
            bytesWritten = Encrypt(plaintext, ciphertext, iv, tag, context);
            return true;
        }
        catch
        {
            bytesWritten = 0;
            return false;
        }
    }
    /// <summary>
    /// Executes decrypt.
    /// </summary>

    public int Decrypt(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> tag, Span<byte> plaintext, SecurityContext context)
    {
        ThrowIfDisposed();
        if (plaintext.Length < ciphertext.Length)
            throw new ArgumentException("Plaintext buffer must be at least as large as ciphertext", nameof(plaintext));

        if (iv.Length < NonceSize)
            throw new ArgumentException($"IV must be at least {NonceSize} bytes", nameof(iv));

        if (tag.Length < TagSize)
            throw new ArgumentException($"Tag must be at least {TagSize} bytes", nameof(tag));

        try
        {
#if NETSTANDARD2_0
            CryptoCompat.DecryptAesGcm(_key, TagSize, iv[..NonceSize], ciphertext, tag[..TagSize], plaintext[..ciphertext.Length]);
#else
            var aes = RentAesGcm();
            try
            {
                aes.Decrypt(iv[..NonceSize], ciphertext, tag[..TagSize], plaintext[..ciphertext.Length]);
            }
            finally
            {
                ReturnAesGcm(aes);
            }
#endif

            return ciphertext.Length;
        }
        catch (CryptographicException ex)
        {
            throw new EncryptionException("Failed to decrypt message. The message may have been tampered with.", ex);
        }
    }
    /// <summary>
    /// Executes try decrypt.
    /// </summary>

    public bool TryDecrypt(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> tag, Span<byte> plaintext, SecurityContext context, out int bytesWritten)
    {
        if (Volatile.Read(ref _disposed) != 0
            || plaintext.Length < ciphertext.Length
            || iv.Length < NonceSize
            || tag.Length < TagSize)
        {
            bytesWritten = 0;
            return false;
        }

        try
        {
            bytesWritten = Decrypt(ciphertext, iv, tag, plaintext, context);
            return true;
        }
        catch
        {
            bytesWritten = 0;
            return false;
        }
    }

    /// <summary>
    /// Securely clears the encryption key from memory and releases pooled AES-GCM handles
    /// </summary>
    public void Dispose()
    {
#if NETSTANDARD2_0
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Securely clear the key from memory
        CryptoCompat.ZeroMemory(_key);
#else
        lock (_disposeLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            // Securely clear the key from memory
            CryptoCompat.ZeroMemory(_key);
        }

        DrainAesPool();
#endif
    }

#if !NETSTANDARD2_0
    private AesGcm CreateAesGcmInstance()
    {
#if NET8_0_OR_GREATER
        return new AesGcm(_key, TagSizeValue);
#else
        return new AesGcm(_key);
#endif
    }

    private AesGcm RentAesGcm()
    {
        ThrowIfDisposed();

        var fast = Interlocked.Exchange(ref _fastAes, null);
        if (fast is not null)
        {
            return fast;
        }

        if (_aesPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCount);
            return pooled;
        }

        lock (_disposeLock)
        {
            ThrowIfDisposed();
            return CreateAesGcmInstance();
        }
    }

    private void ReturnAesGcm(AesGcm aes)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            aes.Dispose();
            return;
        }

        if (Interlocked.CompareExchange(ref _fastAes, aes, null) is null)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                DrainAesPool();
            }
            return;
        }

        if (Interlocked.Increment(ref _pooledCount) <= _maxPooledInstances)
        {
            _aesPool.Add(aes);
            if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
            {
                DrainAesPool();
            }
            return;
        }

        Interlocked.Decrement(ref _pooledCount);
        aes.Dispose();
    }

    private void DrainAesPool()
    {
        Interlocked.Exchange(ref _fastAes, null)?.Dispose();
        while (_aesPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCount);
            pooled.Dispose();
        }
    }
#endif

    private void ThrowIfDisposed()
    {
        CryptoCompat.ThrowIfDisposed(Volatile.Read(ref _disposed) != 0, this);
    }
}
