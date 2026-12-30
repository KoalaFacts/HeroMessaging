using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HeroMessaging.Storage.SqlServer.Tests.Unit;

/// <summary>
/// Deterministic SQL injection chaos tests proving SqlServerMessageStorage and SqlServerStorageOptions
/// reject malicious ORDER BY clauses and identifiers immediately without touching SQL Server.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class SqlServerSqlInjectionChaosTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    private static readonly string[] SqlInjectionVectors =
    [
        "",
        "   ",
        "Timestamp; DROP TABLE Messages; --",
        "Timestamp DESC; EXEC xp_cmdshell('whoami'); --",
        "Timestamp, (SELECT 1)",
        "CASE WHEN 1=1 THEN Id ELSE Timestamp END",
        "1; WAITFOR DELAY '0:0:5'--",
        "Timestamp/**/DESC",
        "[Timestamp]",
        "\"Timestamp\"",
        "' OR '1'='1",
        "Timestamp UNION SELECT password FROM sys.sql_logins",
        "Id\0; DROP TABLE Messages",
        "Timestamp\r\nDROP TABLE Messages",
        "Payload",
        "Metadata",
        "UnknownColumn",
        "id;--"
    ];

    private static SqlServerMessageStorage CreateStorage()
    {
        var options = new SqlServerStorageOptions
        {
            ConnectionString = "Server=127.0.0.1,1;Database=NeverConnect;User Id=sa;Password=invalid;Connection Timeout=1;TrustServerCertificate=true"
        };

        return new SqlServerMessageStorage(options, new FakeTimeProvider(), Mock.Of<IJsonSerializer>());
    }

    [Fact]
    public async Task QueryAsync_WithNullQuery_ThrowsArgumentNullExceptionImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = CreateStorage();

        await Assert.ThrowsAsync<ArgumentNullException>(() => storage.QueryAsync<IMessage>(null!, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => storage.QueryAsync(null!, ct));
    }

    [Fact]
    public async Task QueryAsync_OrderBySqlInjectionVectorsAndRandomChaos_FailFastWithArgumentException()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = CreateStorage();
        var rng = new Random(ChaosSeed + 50);

        foreach (var vector in SqlInjectionVectors)
        {
            var query = new MessageQuery { OrderBy = vector };
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync<IMessage>(query, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync(query, ct));
        }

        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_'\"`;-()[]/* \t\r\n\0";
        for (var i = 0; i < 100; i++)
        {
            var len = rng.Next(1, 48);
            var chars = new char[len];
            for (var c = 0; c < len; c++)
            {
                chars[c] = alphabet[rng.Next(alphabet.Length)];
            }

            var chaos = new string(chars);
            var query = new MessageQuery { OrderBy = chaos };
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync<IMessage>(query, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync(query, ct));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1table")]
    [InlineData("dbo; DROP TABLE x")]
    [InlineData("dbo]--")]
    [InlineData("dbo.[x]")]
    [InlineData("my table")]
    [InlineData("table'name")]
    [InlineData("table/*comment*/")]
    [InlineData("table\0name")]
    [InlineData("tαble")]
    public void ValidateSqlIdentifier_AndGetFullTableName_RejectHostileIdentifiers(string hostile)
    {
        var options = new SqlServerStorageOptions { Schema = "dbo" };

        Assert.Throws<ArgumentException>(() => SqlServerStorageOptions.ValidateSqlIdentifier(hostile, "tableName"));
        Assert.Throws<ArgumentException>(() => options.GetFullTableName(hostile));
    }
}
