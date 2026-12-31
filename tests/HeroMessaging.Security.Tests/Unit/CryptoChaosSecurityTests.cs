using System.Security.Claims;
using System.Text;
using HeroMessaging.Abstractions.Security;
using HeroMessaging.Security.Authentication;
using HeroMessaging.Security.Authorization;
using HeroMessaging.Security.Encryption;
using HeroMessaging.Security.Signing;
using Xunit;

namespace HeroMessaging.Security.Tests.Unit;

/// <summary>
/// Deterministic seeded chaos/adversarial security tests covering AES-GCM encryption,
/// HMAC-SHA256 signing, claims authentication, and policy authorization boundaries.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class CryptoChaosSecurityTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    [Fact]
    public async Task AesGcm_ExhaustiveBitFlips_AcrossCiphertextIvAndTag_AlwaysRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed);
        var context = new SecurityContext(TimeProvider.System);
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();

        int[] sizes = [0, 1, 15, 16, 17, 63, 64, 257, 1024];
        foreach (var size in sizes)
        {
            var plaintext = new byte[size];
            rng.NextBytes(plaintext);

            var encrypted = await encryptor.EncryptAsync(plaintext, context, ct);
            var tag = Assert.IsType<byte[]>(encrypted.AuthenticationTag);

            // Sanity: untouched payload decrypts cleanly.
            var roundTrip = await encryptor.DecryptAsync(encrypted, context, ct);
            Assert.Equal(plaintext, roundTrip);

            var spanOut = new byte[size];
            var spanLen = encryptor.Decrypt(encrypted.Ciphertext, encrypted.InitializationVector, tag, spanOut, context);
            Assert.Equal(size, spanLen);
            Assert.Equal(plaintext, spanOut);

            // Flip one bit per byte position across ciphertext (alternating 0x01 and 0x80).
            for (var i = 0; i < encrypted.Ciphertext.Length; i++)
            {
                var tamperedCt = (byte[])encrypted.Ciphertext.Clone();
                tamperedCt[i] ^= (i & 1) == 0 ? (byte)0x01 : (byte)0x80;

                var tamperedData = new EncryptedData(tamperedCt, encrypted.InitializationVector, encrypted.Algorithm, tag, encrypted.KeyId);
                await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(tamperedData, context, ct));
                Assert.Throws<EncryptionException>(() => encryptor.Decrypt(tamperedCt, encrypted.InitializationVector, tag, spanOut, context));
                Assert.False(encryptor.TryDecrypt(tamperedCt, encrypted.InitializationVector, tag, spanOut, context, out var written));
                Assert.Equal(0, written);
            }

            // Flip every byte position in IV/nonce.
            for (var i = 0; i < encrypted.InitializationVector.Length; i++)
            {
                var tamperedIv = (byte[])encrypted.InitializationVector.Clone();
                tamperedIv[i] ^= 0x55;

                var tamperedData = new EncryptedData(encrypted.Ciphertext, tamperedIv, encrypted.Algorithm, tag, encrypted.KeyId);
                await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(tamperedData, context, ct));
                Assert.Throws<EncryptionException>(() => encryptor.Decrypt(encrypted.Ciphertext, tamperedIv, tag, spanOut, context));
                Assert.False(encryptor.TryDecrypt(encrypted.Ciphertext, tamperedIv, tag, spanOut, context, out var written));
                Assert.Equal(0, written);
            }

            // Flip every byte position in authentication tag.
            for (var i = 0; i < tag.Length; i++)
            {
                var tamperedTag = (byte[])tag.Clone();
                tamperedTag[i] ^= 0xAA;

                var tamperedData = new EncryptedData(encrypted.Ciphertext, encrypted.InitializationVector, encrypted.Algorithm, tamperedTag, encrypted.KeyId);
                await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(tamperedData, context, ct));
                Assert.Throws<EncryptionException>(() => encryptor.Decrypt(encrypted.Ciphertext, encrypted.InitializationVector, tamperedTag, spanOut, context));
                Assert.False(encryptor.TryDecrypt(encrypted.Ciphertext, encrypted.InitializationVector, tamperedTag, spanOut, context, out var written));
                Assert.Equal(0, written);
            }
        }
    }

    [Fact]
    public async Task AesGcm_SeededRandomChaosAndTamperedMetadata_AlwaysRejectedCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 1);
        var context = new SecurityContext(TimeProvider.System);
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        using var otherEncryptor = AesGcmMessageEncryptor.CreateWithRandomKey();

        var plaintext = Encoding.UTF8.GetBytes("Top-secret HeroMessaging chaos payload");
        var validA = await encryptor.EncryptAsync(plaintext, context, ct);
        var validB = await encryptor.EncryptAsync(plaintext, context, ct);
        var tagA = Assert.IsType<byte[]>(validA.AuthenticationTag);
        var tagB = Assert.IsType<byte[]>(validB.AuthenticationTag);

        // Cross-key decryption must fail.
        await Assert.ThrowsAsync<EncryptionException>(() => otherEncryptor.DecryptAsync(validA, context, ct));

        // Cross-message IV/tag substitution must fail.
        var swappedIv = new EncryptedData(validA.Ciphertext, validB.InitializationVector, validA.Algorithm, tagA, validA.KeyId);
        var swappedTag = new EncryptedData(validA.Ciphertext, validA.InitializationVector, validA.Algorithm, tagB, validA.KeyId);
        await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(swappedIv, context, ct));
        await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(swappedTag, context, ct));

        // Tampered algorithm strings must fail.
        string[] hostileAlgorithms =
        [
            "",
            "none",
            "AES-256-CBC",
            "AES-128-GCM",
            "AES-256-GCM\0",
            "aes-256-gcm",
            "AES-256-GCM;DROP TABLE keys;--"
        ];

        foreach (var algo in hostileAlgorithms)
        {
            var badAlgo = new EncryptedData(validA.Ciphertext, validA.InitializationVector, algo, tagA, validA.KeyId);
            await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(badAlgo, context, ct));
        }

        // Wrong-length IVs and tags must fail.
        foreach (var badLen in new[] { 0, 1, 8, 11, 13, 15, 17, 32 })
        {
            if (badLen != encryptor.IVSize)
            {
                var badIv = new EncryptedData(validA.Ciphertext, new byte[badLen], validA.Algorithm, tagA);
                await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(badIv, context, ct));
            }

            if (badLen != encryptor.TagSize)
            {
                var badTag = new EncryptedData(validA.Ciphertext, validA.InitializationVector, validA.Algorithm, new byte[badLen]);
                await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(badTag, context, ct));
            }
        }

        // Missing authentication tag must fail.
        var missingTag = new EncryptedData(validA.Ciphertext, validA.InitializationVector, validA.Algorithm, null);
        await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(missingTag, context, ct));

        // 200 seeded random chaos ciphertexts/IVs/tags must never succeed or throw unexpected exceptions.
        for (var i = 0; i < 200; i++)
        {
            var ctLen = rng.Next(0, 513);
            var cipher = new byte[ctLen];
            var iv = new byte[encryptor.IVSize];
            var tag = new byte[encryptor.TagSize];
            rng.NextBytes(cipher);
            rng.NextBytes(iv);
            rng.NextBytes(tag);

            var chaos = new EncryptedData(cipher, iv, encryptor.Algorithm, tag);
            await Assert.ThrowsAsync<EncryptionException>(() => encryptor.DecryptAsync(chaos, context, ct));

            var dest = new byte[ctLen];
            Assert.False(encryptor.TryDecrypt(cipher, iv, tag, dest, context, out var written));
            Assert.Equal(0, written);
        }
    }

    [Fact]
    public async Task HmacSha256_ExhaustiveMutationsAndChaosPayloads_AlwaysRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var rng = new Random(ChaosSeed + 2);
        var context = new SecurityContext(TimeProvider.System);
        using var signer = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System);
        using var otherSigner = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System);

        var data = new byte[128];
        rng.NextBytes(data);
        var signature = await signer.SignAsync(data, context, ct);

        Assert.True(await signer.VerifyAsync(data, signature, context, ct));
        Assert.True(signer.Verify(data, signature.SignatureBytes, context));

        // Cross-key forgery must fail.
        Assert.False(await otherSigner.VerifyAsync(data, signature, context, ct));
        Assert.False(otherSigner.Verify(data, signature.SignatureBytes, context));

        // Flip every byte of payload.
        for (var i = 0; i < data.Length; i++)
        {
            var tampered = (byte[])data.Clone();
            tampered[i] ^= 0x01;
            Assert.False(await signer.VerifyAsync(tampered, signature, context, ct));
            Assert.False(signer.Verify(tampered, signature.SignatureBytes, context));
        }

        // Flip every byte of signature.
        for (var i = 0; i < signature.SignatureBytes.Length; i++)
        {
            var tamperedSig = (byte[])signature.SignatureBytes.Clone();
            tamperedSig[i] ^= 0x80;
            var wrapped = new MessageSignature(tamperedSig, signature.Algorithm, signature.KeyId, signature.Timestamp);
            Assert.False(await signer.VerifyAsync(data, wrapped, context, ct));
            Assert.False(signer.Verify(data, tamperedSig, context));
        }

        // Wrong signature lengths 0..64 (excluding 32) must return false without throwing.
        for (var len = 0; len <= 64; len++)
        {
            if (len == 32) continue;
            var wrongLen = new byte[len];
            rng.NextBytes(wrongLen);
            var wrapped = new MessageSignature(wrongLen, signature.Algorithm);
            Assert.False(await signer.VerifyAsync(data, wrapped, context, ct));
            Assert.False(signer.Verify(data, wrongLen, context));
        }

        // Wrong algorithm identifiers must throw SignatureVerificationException.
        foreach (var algo in new[] { "", "none", "HMAC-SHA1", "HMAC-SHA512", "HMAC-SHA256\0" })
        {
            var badAlgo = new MessageSignature(signature.SignatureBytes, algo);
            await Assert.ThrowsAsync<SignatureVerificationException>(() => signer.VerifyAsync(data, badAlgo, context, ct));
        }

        // 200 seeded random chaos data/signature pairs must fail verification.
        for (var i = 0; i < 200; i++)
        {
            var payload = new byte[rng.Next(0, 513)];
            var fakeSig = new byte[32];
            rng.NextBytes(payload);
            rng.NextBytes(fakeSig);
            Assert.False(signer.Verify(payload, fakeSig, context));
        }
    }

    [Fact]
    public async Task AuthAndAuthz_ChaosTokensAndFailClosedPolicies_RejectHostileInputs()
    {
        var ct = TestContext.Current.CancellationToken;
        var auth = new ClaimsAuthenticationProvider("ApiKey");
        var registeredCredential = new string('a', 16);
        auth.RegisterApiKey(registeredCredential, "service-a", new Claim(ClaimTypes.Role, "reader"));

        string[] hostileTokens =
        [
            "",
            "   ",
            "\t\r\n",
            registeredCredential + "\0",
            registeredCredential + " ",
            " " + registeredCredential,
            registeredCredential.ToUpperInvariant(),
            registeredCredential[..^1] + "0",
            new string('A', 65536),
            "admin' OR '1'='1"
        ];

        foreach (var token in hostileTokens)
        {
            Assert.Null(await auth.ValidateTokenAsync(token, ct));
            Assert.Null(await auth.AuthenticateAsync(new AuthenticationCredentials("ApiKey", token), ct));
        }

        // Wrong scheme must fail even with the exact registered key.
        Assert.Null(await auth.AuthenticateAsync(new AuthenticationCredentials("Bearer", registeredCredential), ct));
        Assert.Null(await auth.AuthenticateAsync(new AuthenticationCredentials("apikey", registeredCredential), ct));

        // Fail-closed policy guards: all-whitespace role/claim arrays must throw instead of silently weakening or mutating policy.
        var policy = new AuthorizationPolicy("chaos-policy");
        Assert.Throws<ArgumentException>(() => policy.RequireRole(" ", "", "\t\n"));
        Assert.Throws<ArgumentException>(() => policy.RequireClaim("scope", " ", "", "\r\n"));

        // Verify the rejected RequireClaim did not mutate policy state by inserting an empty existence-only claim rule.
        var authNoScope = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "user")], "TestAuth"));
        Assert.True(policy.Evaluate(authNoScope).Succeeded);

        // Verify a rejected RequireClaim on an existing claim rule preserves the original allowed values.
        var scopedPolicy = new AuthorizationPolicy("scoped-chaos-policy").RequireClaim("scope", "read");
        Assert.Throws<ArgumentException>(() => scopedPolicy.RequireClaim("scope", " ", ""));
        var writePrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", "write")], "TestAuth"));
        Assert.False(scopedPolicy.Evaluate(writePrincipal).Succeeded);

        // Unauthenticated principal carrying forged role/claim must still be rejected.
        var authz = new PolicyAuthorizationProvider(requireAuthenticatedUser: true);
        authz.RequireRole("Order", "Delete", "admin");
        var forgedIdentity = new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")]); // authenticationType omitted => IsAuthenticated == false
        var forgedPrincipal = new ClaimsPrincipal(forgedIdentity);
        var forgedResult = await authz.AuthorizeAsync(forgedPrincipal, "Order", "Delete", ct);
        Assert.False(forgedResult.Succeeded);

        // Concurrent chaos authorization evaluation.
        var tasks = Enumerable.Range(0, 64).Select(i => authz.AuthorizeAsync(
            i % 2 == 0 ? null : forgedPrincipal,
            i % 3 == 0 ? "Order" : $"Unknown{i}",
            "Delete",
            ct));
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.False(r.Succeeded));
    }

    [Fact]
    public async Task CryptoPrimitives_PostDisposeConcurrentChaos_AlwaysThrowObjectDisposedException()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = new SecurityContext(TimeProvider.System);
        var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey();
        var signer = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System);

        var data = new byte[32];
        var enc = await encryptor.EncryptAsync(data, context, ct);
        var sig = await signer.SignAsync(data, context, ct);

        encryptor.Dispose();
        encryptor.Dispose(); // idempotent
        signer.Dispose();
        signer.Dispose(); // idempotent

        var tasks = Enumerable.Range(0, 16).Select(async _ =>
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => encryptor.EncryptAsync(data, context, ct));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => encryptor.DecryptAsync(enc, context, ct));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => signer.SignAsync(data, context, ct));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => signer.VerifyAsync(data, sig, context, ct));
        });

        await Task.WhenAll(tasks);
        Assert.False(encryptor.TryEncrypt(data, new byte[32], new byte[12], new byte[16], context, out _));
        Assert.False(encryptor.TryDecrypt(enc.Ciphertext, enc.InitializationVector, enc.AuthenticationTag, new byte[32], context, out _));
        Assert.False(signer.TrySign(data, new byte[32], context, out _));
    }
}
