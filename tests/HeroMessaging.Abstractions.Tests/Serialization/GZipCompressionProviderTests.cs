using System.Text;
using HeroMessaging.Abstractions.Serialization;
using CompressionLevel = HeroMessaging.Abstractions.Configuration.CompressionLevel;

namespace HeroMessaging.Abstractions.Tests.Serialization;

[Trait("Category", "Unit")]
public class GZipCompressionProviderTests
{
    private readonly GZipCompressionProvider _provider;

    public GZipCompressionProviderTests()
    {
        _provider = new GZipCompressionProvider();
    }

    [Fact]
    public async Task CompressAsync_WithData_CompressesSuccessfully()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("This is test data for compression");

        // Act
        var compressed = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(compressed);
        Assert.NotEmpty(compressed);
        Assert.Equal(data, await _provider.DecompressAsync(compressed, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompressAsync_WithEmptyData_ReturnsEmpty()
    {
        // Arrange
        var data = Array.Empty<byte>();

        // Act
        var compressed = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(compressed);
        Assert.Empty(compressed);
    }

    [Fact]
    public async Task CompressAsync_WithNullData_ReturnsEmpty()
    {
        // Arrange
        byte[]? data = null;

        // Act
        var compressed = await _provider.CompressAsync(data!, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(compressed);
        Assert.Empty(compressed);
    }

    [Fact]
    public async Task DecompressAsync_WithCompressedData_DecompressesSuccessfully()
    {
        // Arrange
        var original = Encoding.UTF8.GetBytes("This is test data for compression");
        var compressed = await _provider.CompressAsync(original, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Act
        var decompressed = await _provider.DecompressAsync(compressed, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(original, decompressed);
    }

    [Fact]
    public async Task DecompressAsync_WithEmptyData_ReturnsEmpty()
    {
        // Arrange
        var data = Array.Empty<byte>();

        // Act
        var decompressed = await _provider.DecompressAsync(data, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(decompressed);
        Assert.Empty(decompressed);
    }

    [Fact]
    public async Task DecompressAsync_WithNullData_ReturnsEmpty()
    {
        // Arrange
        byte[]? data = null;

        // Act
        var decompressed = await _provider.DecompressAsync(data!, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(decompressed);
        Assert.Empty(decompressed);
    }

    [Fact]
    public async Task CompressDecompress_RoundTrip_PreservesData()
    {
        // Arrange
        var original = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog");

        // Act
        var compressed = await _provider.CompressAsync(original, CompressionLevel.Optimal, TestContext.Current.CancellationToken);
        var decompressed = await _provider.DecompressAsync(compressed, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(original, decompressed);
    }

    [Fact]
    public async Task CompressAsync_WithDifferentLevels_AllWork()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes(new string('A', 1000));

        // Act
        var fastest = await _provider.CompressAsync(data, CompressionLevel.Fastest, TestContext.Current.CancellationToken);
        var optimal = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);
        var maximum = await _provider.CompressAsync(data, CompressionLevel.Maximum, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotEmpty(fastest);
        Assert.NotEmpty(optimal);
        Assert.NotEmpty(maximum);
        // All levels should compress well for repetitive data
        Assert.True(fastest.Length < data.Length);
        Assert.True(optimal.Length < data.Length);
        Assert.True(maximum.Length < data.Length);
    }

    [Fact]
    public async Task CompressAsync_WithCancellation_Cancels()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes(new string('A', 100000));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await _provider.CompressAsync(data, CompressionLevel.Optimal, cts.Token);
        });
    }

    [Fact]
    public void Compress_Span_CompressesSuccessfully()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("Test data");
        var destination = new byte[_provider.GetMaxCompressedSize(data, CompressionLevel.Optimal)];

        // Act
        var bytesWritten = _provider.Compress(data, destination, CompressionLevel.Optimal);

        // Assert
        Assert.True(bytesWritten > 0);
        Assert.True(bytesWritten <= destination.Length);
    }

    [Fact]
    public void Compress_Span_WithEmptySource_ReturnsZero()
    {
        // Arrange
        var data = Array.Empty<byte>();
        var destination = new byte[100];

        // Act
        var bytesWritten = _provider.Compress(data, destination, CompressionLevel.Optimal);

        // Assert
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public void Decompress_Span_DecompressesSuccessfully()
    {
        // Arrange
        var original = Encoding.UTF8.GetBytes("Test data");
        var compressed = new byte[_provider.GetMaxCompressedSize(original, CompressionLevel.Optimal)];
        var compressedSize = _provider.Compress(original, compressed, CompressionLevel.Optimal);
        var destination = new byte[original.Length];

        // Act
        var bytesWritten = _provider.Decompress(compressed.AsSpan(0, compressedSize), destination);

        // Assert
        Assert.Equal(original.Length, bytesWritten);
        Assert.Equal(original, destination);
    }

    [Fact]
    public void Decompress_Span_WithEmptySource_ReturnsZero()
    {
        // Arrange
        var data = Array.Empty<byte>();
        var destination = new byte[100];

        // Act
        var bytesWritten = _provider.Decompress(data, destination);

        // Assert
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public void TryCompress_WithSufficientSpace_ReturnsTrue()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("Test data");
        var destination = new byte[_provider.GetMaxCompressedSize(data, CompressionLevel.Optimal)];

        // Act
        var success = _provider.TryCompress(data, destination, CompressionLevel.Optimal, out var bytesWritten);

        // Assert
        Assert.True(success);
        Assert.True(bytesWritten > 0);
    }

    [Fact]
    public void TryCompress_WithInsufficientSpace_ReturnsFalse()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes(new string('A', 1000));
        var destination = new byte[10]; // Too small

        // Act
        var success = _provider.TryCompress(data, destination, CompressionLevel.Optimal, out var bytesWritten);

        // Assert
        Assert.False(success);
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public void TryDecompress_WithSufficientSpace_ReturnsTrue()
    {
        // Arrange
        var original = Encoding.UTF8.GetBytes("Test data");
        var compressed = new byte[_provider.GetMaxCompressedSize(original, CompressionLevel.Optimal)];
        var compressedSize = _provider.Compress(original, compressed, CompressionLevel.Optimal);
        var destination = new byte[original.Length];

        // Act
        var success = _provider.TryDecompress(compressed.AsSpan(0, compressedSize), destination, out var bytesWritten);

        // Assert
        Assert.True(success);
        Assert.Equal(original.Length, bytesWritten);
    }

    [Fact]
    public void TryDecompress_WithInsufficientSpace_ReturnsFalse()
    {
        // Arrange
        var original = Encoding.UTF8.GetBytes("Test data");
        var compressed = new byte[_provider.GetMaxCompressedSize(original, CompressionLevel.Optimal)];
        var compressedSize = _provider.Compress(original, compressed, CompressionLevel.Optimal);
        var destination = new byte[5]; // Too small

        // Act
        var success = _provider.TryDecompress(compressed.AsSpan(0, compressedSize), destination, out var bytesWritten);

        // Assert
        Assert.False(success);
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public async Task GetMaxCompressedSize_ReturnsReasonableEstimate()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("Test data");

        // Act
        var maxSize = _provider.GetMaxCompressedSize(data, CompressionLevel.Optimal);

        // Assert
        Assert.True(maxSize > data.Length);
        var compressed = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);
        Assert.True(maxSize >= compressed.Length);
    }

    [Fact]
    public void GetMaxCompressedSize_WithEmptyData_ReturnsMinimumSize()
    {
        // Arrange
        var data = Array.Empty<byte>();

        // Act
        var maxSize = _provider.GetMaxCompressedSize(data, CompressionLevel.Optimal);

        // Assert
        Assert.True(maxSize >= 0);
    }

    [Fact]
    public async Task LargeData_CompressesAndDecompresses()
    {
        // Arrange
        var largeData = new byte[1024 * 1024]; // 1 MB
        new Random(42).NextBytes(largeData);

        // Act
        var compressed = await _provider.CompressAsync(largeData, CompressionLevel.Optimal, TestContext.Current.CancellationToken);
        var decompressed = await _provider.DecompressAsync(compressed, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(largeData, decompressed);
        Assert.True(compressed.Length <= _provider.GetMaxCompressedSize(largeData, CompressionLevel.Optimal));
    }

    [Fact]
    public async Task HighlyCompressibleData_AchievesGoodCompression()
    {
        // Arrange
        var repetitiveData = Encoding.UTF8.GetBytes(new string('A', 10000));

        // Act
        var compressed = await _provider.CompressAsync(repetitiveData, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(compressed.Length < repetitiveData.Length / 10); // Should compress very well
    }

    [Fact]
    public async Task RandomData_HasLimitedCompression()
    {
        // Arrange
        var randomData = new byte[1000];
        new Random(42).NextBytes(randomData);

        // Act
        var compressed = await _provider.CompressAsync(randomData, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        // Random data doesn't compress well, might even be larger
        Assert.NotEmpty(compressed);
    }

    [Fact]
    public void ImplementsICompressionProvider()
    {
        // Arrange & Act
        var provider = new GZipCompressionProvider();

        // Assert
        Assert.IsAssignableFrom<ICompressionProvider>(provider);
    }

    [Fact]
    public async Task MultipleOperations_ProduceConsistentResults()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("Consistent test data");

        // Act
        var compressed1 = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);
        var compressed2 = await _provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(compressed1, compressed2);
    }

    [Fact]
    public async Task ThreadSafety_ParallelOperations_Work()
    {
        // Arrange
        var data = Encoding.UTF8.GetBytes("Thread safety test");
        var tasks = new List<Task<byte[]>>();

        // Act
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(_provider.CompressAsync(data, CompressionLevel.Optimal, TestContext.Current.CancellationToken).AsTask());
        }
        var compressedResults = await Task.WhenAll(tasks);

        // Assert
        var first = compressedResults[0];
        Assert.All(compressedResults, compressed => Assert.Equal(first, compressed));
    }

    [Fact]
    public async Task DecompressAsync_ExactMaxBoundarySucceeds_AndOneByteOverThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = new byte[1024];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        var compressed = await _provider.CompressAsync(payload, CompressionLevel.Optimal, ct);

        var exact = new GZipCompressionProvider(maxDecompressedSize: payload.Length);
        var decoded = await exact.DecompressAsync(compressed, ct);
        Assert.Equal(payload, decoded);

        var oneTooSmall = new GZipCompressionProvider(maxDecompressedSize: payload.Length - 1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await oneTooSmall.DecompressAsync(compressed, ct));
    }

    [Fact]
    public void CompressAndDecompressSpan_RoundTrips_AndEnforcesBounds()
    {
        var source = Encoding.UTF8.GetBytes(new string('Z', 512));
        var compressedBuffer = new byte[1024];
        var compressedLength = _provider.Compress(source, compressedBuffer, CompressionLevel.Optimal);
        Assert.True(compressedLength > 0);

        var decompressedBuffer = new byte[512];
        var decompressedLength = _provider.Decompress(compressedBuffer.AsSpan(0, compressedLength), decompressedBuffer);
        Assert.Equal(source.Length, decompressedLength);
        Assert.Equal(source, decompressedBuffer);

        var tooSmall = new byte[128];
        Assert.Throws<ArgumentException>(() =>
            _provider.Decompress(compressedBuffer.AsSpan(0, compressedLength), tooSmall));
        Assert.False(_provider.TryDecompress(compressedBuffer.AsSpan(0, compressedLength), tooSmall, out var failedWritten));
        Assert.Equal(0, failedWritten);

        var tinyLimit = new GZipCompressionProvider(maxDecompressedSize: 64);
        Assert.Throws<InvalidOperationException>(() =>
            tinyLimit.Decompress(compressedBuffer.AsSpan(0, compressedLength), new byte[512]));
    }
}
