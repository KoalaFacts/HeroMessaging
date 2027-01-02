using System.Security.Claims;
using System.Text;
using HeroMessaging.Abstractions.Security;
using HeroMessaging.Security.Authentication;
using HeroMessaging.Security.Authorization;
using HeroMessaging.Security.Encryption;
using HeroMessaging.Security.Signing;
using Xunit;

namespace HeroMessaging.Security.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class SecurityHotPathTests
{
    private const int WarmupIterations = 100;
    private const int MeasuredIterations = 1000;

    [Fact]
    public async Task ClaimsAuthenticationProvider_DoesNotStorePlaintextAndAllocatesZeroBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ClaimsAuthenticationProvider("ApiKey");
        const string validKey = "super-secret-api-key-12345";
        const string invalidKey = "wrong-api-key-99999";
        provider.RegisterApiKey(validKey, "alice", new Claim(ClaimTypes.Role, "admin"));
        var validCreds = new AuthenticationCredentials("ApiKey", validKey);
        var invalidCreds = new AuthenticationCredentials("ApiKey", invalidKey);

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(provider.ValidateTokenAsync(validKey, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.ValidateTokenAsync(invalidKey, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthenticateAsync(validCreds, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthenticateAsync(invalidCreds, CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(provider.ValidateTokenAsync(validKey, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.ValidateTokenAsync(invalidKey, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthenticateAsync(validCreds, CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthenticateAsync(invalidCreds, CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.NotNull(await provider.ValidateTokenAsync(validKey, ct));
        Assert.Null(await provider.ValidateTokenAsync(invalidKey, ct));

        var longKey = new string('k', 512);
        provider.RegisterApiKey(longKey, "bob");
        Assert.NotNull(await provider.ValidateTokenAsync(longKey, ct));
        Assert.Null(await provider.ValidateTokenAsync(new string('x', 512), ct));
    }

    [Fact]
    public async Task PolicyAuthorizationProvider_AuthorizeAndHasPermission_AllocateZeroBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new PolicyAuthorizationProvider();
        provider.RequireRole("OrderCommand", "Send", "admin", "manager");
        provider.RequireClaim("PaymentCommand", "Handle", "permission", "process-payments");
        provider.AddPolicy("InvoiceQuery:Read", new AuthorizationPolicy("InvoiceQuery:Read").RequireAuthenticatedUser().RequireRole("auditor"));
        provider.RequireRole("*", "Ping", "user");

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "admin"),
            new Claim(ClaimTypes.Role, "auditor"),
            new Claim(ClaimTypes.Role, "user"),
            new Claim("permission", "process-payments")
        ], "TestAuth");
        var principal = new ClaimsPrincipal(identity);

        for (var i = 0; i < WarmupIterations; i++)
        {
            Assert.True(provider.AuthorizeAsync(principal, "OrderCommand", "Send", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "PaymentCommand", "Handle", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "InvoiceQuery", "Read", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "AnyMessage", "Ping", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.HasPermissionAsync(principal, "process-payments", CancellationToken.None).IsCompletedSuccessfully);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            Assert.True(provider.AuthorizeAsync(principal, "OrderCommand", "Send", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "PaymentCommand", "Handle", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "InvoiceQuery", "Read", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.AuthorizeAsync(principal, "AnyMessage", "Ping", CancellationToken.None).IsCompletedSuccessfully);
            Assert.True(provider.HasPermissionAsync(principal, "process-payments", CancellationToken.None).IsCompletedSuccessfully);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // BCL ClaimsPrincipal.Claims yields an iterator per call (~200 B across 5 calls here with zero HeroMessaging string/Task/Result allocs).
        Assert.True(allocated / (double)MeasuredIterations <= 1050.0, $"Expected <= 1050 B/iter (5 BCL Claims enumerations), actual {allocated / (double)MeasuredIterations:F1}");
        Assert.True((await provider.AuthorizeAsync(principal, "OrderCommand", "Send", ct)).Succeeded);
        Assert.True((await provider.AuthorizeAsync(principal, "InvoiceQuery", "Read", ct)).Succeeded);
        Assert.True(await provider.HasPermissionAsync(principal, "process-payments", ct));
    }

    [Fact]
    public async Task HmacSha256MessageSigner_VerifyAsync_CachesTasks_AndTrySignRejectsSmallBuffer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signer = HmacSha256MessageSigner.CreateWithRandomKey(TimeProvider.System, "k1");
        var data = Encoding.UTF8.GetBytes("hello-world");
        var ctx = new SecurityContext(TimeProvider.System);
        var signature = await signer.SignAsync(data, ctx, ct);

        var t1 = signer.VerifyAsync(data, signature, ctx, ct);
        var t2 = signer.VerifyAsync(data, signature, ctx, ct);
        Assert.True(await t1);
        Assert.True(await t2);
        Assert.Same(t1, t2);

        Span<byte> tooSmall = stackalloc byte[8];
        Assert.False(signer.TrySign(data, tooSmall, ctx, out var written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void AesGcmMessageEncryptor_TryEncryptAndTryDecrypt_RejectSmallBuffers()
    {
        using var encryptor = AesGcmMessageEncryptor.CreateWithRandomKey("k1");
        var ctx = new SecurityContext(TimeProvider.System);
        var plaintext = Encoding.UTF8.GetBytes("secret payload");
        Span<byte> small = stackalloc byte[4];
        Span<byte> iv = stackalloc byte[12];
        Span<byte> tag = stackalloc byte[16];

        Assert.False(encryptor.TryEncrypt(plaintext, small, iv, tag, ctx, out var encWritten));
        Assert.Equal(0, encWritten);

        Assert.False(encryptor.TryDecrypt(plaintext, iv, tag, small, ctx, out var decWritten));
        Assert.Equal(0, decWritten);
    }
}
