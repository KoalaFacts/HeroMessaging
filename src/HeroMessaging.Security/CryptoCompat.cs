using System.Runtime.CompilerServices;
using System.Security.Cryptography;
#if NETSTANDARD2_0
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
#endif

namespace HeroMessaging.Security;

internal static class CryptoCompat
{
    public static void ThrowIfDisposed(bool disposed, object instance)
    {
#if NET7_0_OR_GREATER
        ObjectDisposedException.ThrowIf(disposed, instance);
#else
        if (disposed)
        {
            throw new ObjectDisposedException(instance.GetType().FullName);
        }
#endif
    }

    public static void FillRandom(Span<byte> destination)
    {
#if NETSTANDARD2_0
        var temp = new byte[destination.Length];
        try
        {
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(temp);
            }
            temp.CopyTo(destination);
        }
        finally
        {
            ZeroMemory(temp);
        }
#else
        RandomNumberGenerator.Fill(destination);
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void ZeroMemory(Span<byte> buffer)
    {
#if NETSTANDARD2_0
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = 0;
        }
#else
        CryptographicOperations.ZeroMemory(buffer);
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
#if NETSTANDARD2_0
        if (left.Length != right.Length)
        {
            return false;
        }

        int diff = 0;
        for (int i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }
        return diff == 0;
#else
        return CryptographicOperations.FixedTimeEquals(left, right);
#endif
    }

    public static byte[] ComputeHmacSha256(byte[] key, byte[] data)
    {
#if NET5_0_OR_GREATER
        return HMACSHA256.HashData(key, data);
#else
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(data);
#endif
    }

    public static bool TryComputeHmacSha256(byte[] key, ReadOnlySpan<byte> data, Span<byte> destination, out int bytesWritten)
    {
#if NETSTANDARD2_0
        if (destination.Length < 32)
        {
            bytesWritten = 0;
            return false;
        }

        var dataCopy = data.ToArray();
        byte[]? hash = null;
        try
        {
            using var hmac = new HMACSHA256(key);
            hash = hmac.ComputeHash(dataCopy);
            hash.CopyTo(destination);
            bytesWritten = hash.Length;
            return true;
        }
        finally
        {
            ZeroMemory(dataCopy);
            if (hash is not null)
            {
                ZeroMemory(hash);
            }
        }
#elif NET5_0_OR_GREATER
        return HMACSHA256.TryHashData(key, data, destination, out bytesWritten);
#else
        using var hmac = new HMACSHA256(key);
        return hmac.TryComputeHash(data, destination, out bytesWritten);
#endif
    }

#if NETSTANDARD2_0
    public static void EncryptAesGcm(
        byte[] key,
        int tagSizeBytes,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag)
    {
        var cipher = new GcmBlockCipher(new AesEngine());
        var parameters = new AeadParameters(new KeyParameter(key), tagSizeBytes * 8, nonce.ToArray());
        cipher.Init(true, parameters);

        var input = plaintext.ToArray();
        var output = new byte[cipher.GetOutputSize(input.Length)];
        try
        {
            int len = cipher.ProcessBytes(input, 0, input.Length, output, 0);
            cipher.DoFinal(output, len);

            output.AsSpan(0, input.Length).CopyTo(ciphertext);
            output.AsSpan(input.Length, tagSizeBytes).CopyTo(tag);
        }
        finally
        {
            ZeroMemory(input);
            ZeroMemory(output);
        }
    }

    public static void DecryptAesGcm(
        byte[] key,
        int tagSizeBytes,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext)
    {
        try
        {
            var cipher = new GcmBlockCipher(new AesEngine());
            var parameters = new AeadParameters(new KeyParameter(key), tagSizeBytes * 8, nonce.ToArray());
            cipher.Init(false, parameters);

            var combined = new byte[ciphertext.Length + tag.Length];
            byte[]? output = null;
            try
            {
                ciphertext.CopyTo(combined);
                tag.CopyTo(combined.AsSpan(ciphertext.Length));

                output = new byte[cipher.GetOutputSize(combined.Length)];
                int len = cipher.ProcessBytes(combined, 0, combined.Length, output, 0);
                len += cipher.DoFinal(output, len);

                output.AsSpan(0, len).CopyTo(plaintext);
            }
            finally
            {
                ZeroMemory(combined);
                if (output is not null)
                {
                    ZeroMemory(output);
                }
            }
        }
        catch (InvalidCipherTextException ex)
        {
            throw new CryptographicException("Authentication tag mismatch during AES-GCM decryption.", ex);
        }
    }
#endif
}
