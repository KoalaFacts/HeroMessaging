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
}
