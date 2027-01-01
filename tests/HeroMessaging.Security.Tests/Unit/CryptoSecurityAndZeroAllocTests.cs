using System.Text;
using HeroMessaging.Abstractions.Security;
using HeroMessaging.Security.Encryption;
using HeroMessaging.Security.Signing;
using Xunit;

namespace HeroMessaging.Security.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CryptoSecurityAndZeroAllocTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(13)]
    public async Task AesGcmDecryptAsync_WithInvalidIvLength_ThrowsEncryptionException(int ivLength)
    {
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        var context = new SecurityContext(TimeProvider.System);
        var encrypted = await encryptor.EncryptAsync(
            Encoding.UTF8.GetBytes("secret"),
            context,
            TestContext.Current.CancellationToken);

        var malformed = new EncryptedData(
            encrypted.Ciphertext,
            new byte[ivLength],
            encrypted.Algorithm,
            encrypted.AuthenticationTag,
            encrypted.KeyId);

        await Assert.ThrowsAsync<EncryptionException>(() =>
            encryptor.DecryptAsync(malformed, context, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void EncryptedData_WithNullIv_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new EncryptedData(
            [1, 2, 3],
            null!,
            "AES-256-GCM",
            new byte[16]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(17)]
    public async Task AesGcmDecryptAsync_WithInvalidTagLength_ThrowsEncryptionException(int tagLength)
    {
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        var context = new SecurityContext(TimeProvider.System);
        var encrypted = await encryptor.EncryptAsync(
            Encoding.UTF8.GetBytes("secret"),
            context,
            TestContext.Current.CancellationToken);

        var malformed = new EncryptedData(
            encrypted.Ciphertext,
            encrypted.InitializationVector,
            encrypted.Algorithm,
            new byte[tagLength],
            encrypted.KeyId);

        await Assert.ThrowsAsync<EncryptionException>(() =>
            encryptor.DecryptAsync(malformed, context, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public async Task HmacVerifyAsync_WithWrongSignatureLength_ReturnsFalse(int signatureLength)
    {
        using var signer = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System);
        var context = new SecurityContext(TimeProvider.System);
        var data = Encoding.UTF8.GetBytes("payload");
        var signature = new MessageSignature(
            new byte[signatureLength],
            signer.Algorithm,
            null,
            TimeProvider.System.GetUtcNow());

        var result = await signer.VerifyAsync(data, signature, context, TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public void MessageSignature_WithNullSignatureBytes_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new MessageSignature(
            null!,
            "HMAC-SHA256",
            null,
            TimeProvider.System.GetUtcNow()));
    }

    [Fact]
    public void HmacSpanSignAndVerify_AllocateZeroBytesInSteadyState()
    {
        using var signer = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System);
        var context = new SecurityContext(TimeProvider.System);
        var data = Encoding.UTF8.GetBytes("zero-allocation hmac hot path payload");
        var signature = new byte[signer.SignatureSize];

        for (var i = 0; i < 64; i++)
        {
            var written = signer.Sign(data, signature, context);
            if (written != 32 || !signer.Verify(data, signature, context))
            {
                throw new InvalidOperationException("Warmup HMAC sign/verify failed.");
            }
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var written = signer.Sign(data, signature, context);
            if (written != 32 || !signer.Verify(data, signature, context))
            {
                throw new InvalidOperationException("Steady-state HMAC sign/verify failed.");
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void AesGcmSpanEncryptAndDecrypt_AllocateZeroBytesInSteadyState()
    {
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        var context = new SecurityContext(TimeProvider.System);
        var plaintext = Encoding.UTF8.GetBytes("zero-allocation aes-gcm hot path payload");
        var ciphertext = new byte[plaintext.Length];
        var decrypted = new byte[plaintext.Length];
        var iv = new byte[encryptor.IVSize];
        var tag = new byte[encryptor.TagSize];

        for (var i = 0; i < 64; i++)
        {
            encryptor.Encrypt(plaintext, ciphertext, iv, tag, context);
            encryptor.Decrypt(ciphertext, iv, tag, decrypted, context);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var encryptedLen = encryptor.Encrypt(plaintext, ciphertext, iv, tag, context);
            var decryptedLen = encryptor.Decrypt(ciphertext, iv, tag, decrypted, context);
            if (encryptedLen != plaintext.Length || decryptedLen != plaintext.Length)
            {
                throw new InvalidOperationException("Unexpected AES-GCM byte count.");
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task AesGcm_ConcurrentEncryptDecryptAndDispose_IsThreadSafe()
    {
        var ct = TestContext.Current.CancellationToken;
        var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        var context = new SecurityContext(TimeProvider.System);
        var plaintext = Encoding.UTF8.GetBytes("concurrent pooled aes-gcm payload");
        const int workerCount = 8;
        using var started = new CountdownEvent(workerCount);
        using var startGate = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, workerCount).Select(_ => Task.Factory.StartNew(async () =>
        {
            var ciphertext = new byte[plaintext.Length];
            var decrypted = new byte[plaintext.Length];
            var iv = new byte[encryptor.IVSize];
            var tag = new byte[encryptor.TagSize];

            startGate.Wait(ct);
            for (var i = 0; i < 200; i++)
            {
                if (i == 4)
                {
                    started.Signal();
                }

                try
                {
                    encryptor.Encrypt(plaintext, ciphertext, iv, tag, context);
                    encryptor.Decrypt(ciphertext, iv, tag, decrypted, context);
                    Assert.Equal(plaintext, decrypted);

                    if ((i & 31) == 0)
                    {
                        var encrypted = await encryptor.EncryptAsync(plaintext, context, ct);
                        var roundTrip = await encryptor.DecryptAsync(encrypted, context, ct);
                        Assert.Equal(plaintext, roundTrip);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Expected once concurrent Dispose() completes.
                    return;
                }
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();

        // Release all dedicated workers simultaneously and overlap Dispose() while they actively rent/return handles.
        startGate.Set();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10), ct));
        encryptor.Dispose();
        encryptor.Dispose();

        await Task.WhenAll(tasks);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => encryptor.EncryptAsync(plaintext, context, ct));
        Assert.Throws<ObjectDisposedException>(() =>
            encryptor.Encrypt(plaintext, new byte[plaintext.Length], new byte[encryptor.IVSize], new byte[encryptor.TagSize], context));
    }
}
