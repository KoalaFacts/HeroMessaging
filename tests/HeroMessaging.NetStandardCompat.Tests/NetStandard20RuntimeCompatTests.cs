using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HeroMessaging.NetStandardCompat.Tests;

[Trait("Category", "Unit")]
public sealed class NetStandard20RuntimeCompatTests
{
    private static readonly string[] TargetAssemblies =
    [
        "HeroMessaging.Abstractions",
        "HeroMessaging.RingBuffer",
        "HeroMessaging",
        "HeroMessaging.Security"
    ];

    private delegate void ThrowIfNullDelegate(object? argument, string? paramName);
    private delegate void ThrowIfIntDelegate(int value, string? paramName);
    private delegate bool ContainsDelegate(string? text, string value, StringComparison comparison);
    private delegate void FillRandomDelegate(Span<byte> destination);
    private delegate void ZeroMemoryDelegate(Span<byte> buffer);
    private delegate bool FixedTimeEqualsDelegate(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);
    private delegate bool TryComputeHmacSha256Delegate(byte[] key, ReadOnlySpan<byte> data, Span<byte> destination, out int bytesWritten);
    private delegate void EncryptAesGcmDelegate(byte[] key, int tagSizeBytes, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag);
    private delegate void DecryptAesGcmDelegate(byte[] key, int tagSizeBytes, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext);

    [Fact]
    public void LoadedAssemblies_TargetNetStandard20()
    {
        var context = new NetStandard20LoadContext();
        try
        {
            foreach (var name in TargetAssemblies)
            {
                var assembly = context.LoadNetStandard20Assembly(name);
                var tfm = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
                Assert.Equal(".NETStandard,Version=v2.0", tfm);
            }
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public async Task CompatibilityHelpers_NetStandard20_DelayAndWaitAndGuardsWorkAtRuntime()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = new NetStandard20LoadContext();
        try
        {
            var heroAssembly = context.LoadNetStandard20Assembly("HeroMessaging");
            var helpersType = heroAssembly.GetType("HeroMessaging.Utilities.CompatibilityHelpers", throwOnError: true)!;

            // DelayAsync using netstandard2.0 TimeProvider timer path
            var delayAsync = helpersType.GetMethod("DelayAsync", BindingFlags.Public | BindingFlags.Static)!;
            var fakeTime = new FakeTimeProvider();
            var delayTask = (Task)delayAsync.Invoke(null, [TimeSpan.FromSeconds(5), fakeTime, ct])!;
            Assert.False(delayTask.IsCompleted);

            fakeTime.Advance(TimeSpan.FromSeconds(5));
            await delayTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(delayTask.IsCompletedSuccessfully);

            using (var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var cancelledDelay = (Task)delayAsync.Invoke(null, [TimeSpan.FromSeconds(30), fakeTime, cancelCts.Token])!;
                cancelCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledDelay);
            }

            // WaitAsync(Task, CancellationToken)
            var waitTaskWithCt = helpersType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "WaitAsync" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingWait = (Task)waitTaskWithCt.Invoke(null, [tcs.Task, ct])!;
            Assert.False(pendingWait.IsCompleted);
            tcs.SetResult(true);
            await pendingWait.WaitAsync(TimeSpan.FromSeconds(5), ct);

            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var waitCancelled = (Task)waitTaskWithCt.Invoke(null, [never.Task, waitCts.Token])!;
                waitCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitCancelled);
            }

            // WaitAsync<TResult>(Task<TResult>, CancellationToken)
            var waitGenericWithCt = helpersType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "WaitAsync" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
                .MakeGenericMethod(typeof(int));
            var resultTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingResult = (Task<int>)waitGenericWithCt.Invoke(null, [resultTcs.Task, ct])!;
            resultTcs.SetResult(42);
            Assert.Equal(42, await pendingResult.WaitAsync(TimeSpan.FromSeconds(5), ct));

            using (var genericCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var neverResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var cancelledGeneric = (Task<int>)waitGenericWithCt.Invoke(null, [neverResult.Task, genericCts.Token])!;
                genericCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledGeneric);
            }

            // WaitAsync(Task, TimeSpan, CancellationToken)
            var waitWithTimeout = helpersType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "WaitAsync" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 3);
            await (Task)waitWithTimeout.Invoke(null, [Task.CompletedTask, TimeSpan.FromSeconds(5), ct])!;
            var neverTimeout = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Assert.ThrowsAsync<TimeoutException>(() =>
                (Task)waitWithTimeout.Invoke(null, [neverTimeout.Task, TimeSpan.FromMilliseconds(50), ct])!);

            // Guards & helpers
            var throwIfNull = helpersType.GetMethod("ThrowIfNull", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<ThrowIfNullDelegate>();
            var nullEx = Assert.Throws<ArgumentNullException>(() => throwIfNull(null, "arg"));
            Assert.Equal("arg", nullEx.ParamName);
            throwIfNull(new object(), "arg");

            var throwIfNegativeOrZero = helpersType.GetMethod("ThrowIfNegativeOrZero", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<ThrowIfIntDelegate>();
            Assert.Throws<ArgumentOutOfRangeException>(() => throwIfNegativeOrZero(0, "count"));
            Assert.Throws<ArgumentOutOfRangeException>(() => throwIfNegativeOrZero(-5, "count"));
            throwIfNegativeOrZero(1, "count");

            var throwIfNegative = helpersType.GetMethod("ThrowIfNegative", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<ThrowIfIntDelegate>();
            Assert.Throws<ArgumentOutOfRangeException>(() => throwIfNegative(-1, "offset"));
            throwIfNegative(0, "offset");

            var contains = helpersType.GetMethod("Contains", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<ContainsDelegate>();
            Assert.True(contains("HeroMessaging", "messaging", StringComparison.OrdinalIgnoreCase));
            Assert.False(contains("HeroMessaging", "messaging", StringComparison.Ordinal));
            Assert.False(contains(null, "messaging", StringComparison.OrdinalIgnoreCase));

            var sharedRandom = helpersType.GetMethod("SharedRandom", BindingFlags.NonPublic | BindingFlags.Static)!;
            var random = Assert.IsType<Random>(sharedRandom.Invoke(null, null));
            Assert.InRange(random.Next(0, 100), 0, 99);

            var isEnumDefined = helpersType.GetMethod("IsEnumDefined", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(DayOfWeek));
            Assert.True((bool)isEnumDefined.Invoke(null, [DayOfWeek.Monday])!);
            Assert.False((bool)isEnumDefined.Invoke(null, [(DayOfWeek)999])!);

            var setCanceled = helpersType.GetMethod("SetCanceled", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string));
            var canceledTcs = new TaskCompletionSource<string>();
            using var cancelSource = new CancellationTokenSource();
            cancelSource.Cancel();
            setCanceled.Invoke(null, [canceledTcs, cancelSource.Token]);
            Assert.True(canceledTcs.Task.IsCanceled);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void Security_NetStandard20_BouncyCastleAesGcmAndHmacWorkAtRuntime()
    {
        var context = new NetStandard20LoadContext();
        try
        {
            var securityAssembly = context.LoadNetStandard20Assembly("HeroMessaging.Security");
            var compatType = securityAssembly.GetType("HeroMessaging.Security.CryptoCompat", throwOnError: true)!;

            var fillRandom = compatType.GetMethod("FillRandom", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<FillRandomDelegate>();
            var zeroMemory = compatType.GetMethod("ZeroMemory", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<ZeroMemoryDelegate>();
            var fixedTimeEquals = compatType.GetMethod("FixedTimeEquals", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<FixedTimeEqualsDelegate>();
            var tryComputeHmac = compatType.GetMethod("TryComputeHmacSha256", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<TryComputeHmacSha256Delegate>();
            var encryptAesGcm = compatType.GetMethod("EncryptAesGcm", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<EncryptAesGcmDelegate>();
            var decryptAesGcm = compatType.GetMethod("DecryptAesGcm", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<DecryptAesGcmDelegate>();
            var throwIfDisposed = compatType.GetMethod("ThrowIfDisposed", BindingFlags.Public | BindingFlags.Static)!;

            // FillRandom & ZeroMemory
            var key = new byte[32];
            var nonce = new byte[12];
            fillRandom(key);
            fillRandom(nonce);
            Assert.Contains(key, b => b != 0);

            var scratch = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            zeroMemory(scratch);
            Assert.All(scratch, b => Assert.Equal(0, b));

            // FixedTimeEquals
            Assert.True(fixedTimeEquals([1, 2, 3], [1, 2, 3]));
            Assert.False(fixedTimeEquals([1, 2, 3], [1, 2, 4]));
            Assert.False(fixedTimeEquals([1, 2], [1, 2, 3]));

            // TryComputeHmacSha256 (normal + buffer too small)
            var payload = Encoding.UTF8.GetBytes("netstandard2.0 runtime compatibility payload");
            var small = new byte[16];
            Assert.False(tryComputeHmac(key, payload, small, out var smallWritten));
            Assert.Equal(0, smallWritten);

            var mac = new byte[32];
            Assert.True(tryComputeHmac(key, payload, mac, out var macWritten));
            Assert.Equal(32, macWritten);
            var expectedMac = HMACSHA256.HashData(key, payload);
            Assert.True(fixedTimeEquals(mac, expectedMac));

            // EncryptAesGcm & DecryptAesGcm via BouncyCastle path
            const int tagSize = 16;
            var ciphertext = new byte[payload.Length];
            var tag = new byte[tagSize];
            encryptAesGcm(key, tagSize, nonce, payload, ciphertext, tag);

            var decrypted = new byte[payload.Length];
            decryptAesGcm(key, tagSize, nonce, ciphertext, tag, decrypted);
            Assert.Equal(payload, decrypted);

            // Tampered tag must throw CryptographicException
            var tamperedTag = (byte[])tag.Clone();
            tamperedTag[0] ^= 0xFF;
            Assert.Throws<CryptographicException>(() =>
                decryptAesGcm(key, tagSize, nonce, ciphertext, tamperedTag, decrypted));

            // ThrowIfDisposed
            throwIfDisposed.Invoke(null, [false, this]);
            var tie = Assert.Throws<TargetInvocationException>(() => throwIfDisposed.Invoke(null, [true, this]));
            Assert.IsType<ObjectDisposedException>(tie.InnerException);
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed class NetStandard20LoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly string RepoRoot = FindRepoRoot();
        private static readonly string Configuration =
#if DEBUG
            "Debug";
#else
            "Release";
#endif

        public Assembly LoadNetStandard20Assembly(string assemblyName)
        {
            var path = Path.Combine(RepoRoot, "src", assemblyName, "bin", Configuration, "netstandard2.0", $"{assemblyName}.dll");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"Expected netstandard2.0 build output at '{path}'. Build the solution before running this test.",
                    path);
            }

            return LoadFromAssemblyPath(path);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is not null && TargetAssemblies.Contains(assemblyName.Name, StringComparer.OrdinalIgnoreCase))
            {
                var candidate = Path.Combine(
                    RepoRoot, "src", assemblyName.Name, "bin", Configuration, "netstandard2.0", $"{assemblyName.Name}.dll");
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }

            if (string.Equals(assemblyName.Name, "Microsoft.Bcl.TimeProvider", StringComparison.OrdinalIgnoreCase))
            {
                // net8.0+ has System.TimeProvider inbox; load the matching type-forwarding shim when present
                // so netstandard2.0 assemblies bind to the exact same System.TimeProvider type as FakeTimeProvider.
                var shimPath = Path.Combine(AppContext.BaseDirectory, "Microsoft.Bcl.TimeProvider.dll");
                if (File.Exists(shimPath))
                {
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(shimPath);
                }

                return typeof(TimeProvider).Assembly;
            }

            // Fall back to Default ALC so BCL/Microsoft.Extensions/BouncyCastle share runtime type identities.
            return null;
        }

        private static string FindRepoRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "HeroMessaging.slnx")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }

            throw new InvalidOperationException($"Could not locate repository root from {AppContext.BaseDirectory}.");
        }
    }
}
