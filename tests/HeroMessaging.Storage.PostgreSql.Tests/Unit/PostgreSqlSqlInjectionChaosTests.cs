using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HeroMessaging.Storage.PostgreSql.Tests.Unit;

/// <summary>
/// Deterministic SQL injection chaos tests proving PostgreSqlMessageStorage and PostgreSqlStorageOptions
/// reject malicious ORDER BY clauses and identifiers immediately without touching PostgreSQL.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Security")]
public sealed class PostgreSqlSqlInjectionChaosTests
{
    private const int ChaosSeed = 0x5EED_C4A0;

    private static readonly string[] SqlInjectionVectors =
    [
        "",
        "   ",
        "timestamp; DROP TABLE messages; --",
        "timestamp DESC; COPY (SELECT 1) TO PROGRAM 'id'; --",
        "$$; SELECT pg_sleep(5); $$",
        "(SELECT CASE WHEN 1=1 THEN id ELSE timestamp END)",
        "timestamp/**/DESC",
        "\"timestamp\"",
        "' OR '1'='1",
        "timestamp UNION SELECT usename FROM pg_user",
        "id\0; DROP TABLE messages",
        "timestamp\r\nDROP TABLE messages",
        "payload",
        "metadata",
        "unknown_column",
        "id;--"
    ];

    private static PostgreSqlMessageStorage CreateStorage()
    {
        var options = new PostgreSqlStorageOptions
        {
            ConnectionString = "Host=127.0.0.1;Port=1;Database=never_connect;Username=pg;Password=invalid;Timeout=1"
        };

        return new PostgreSqlMessageStorage(options, new FakeTimeProvider(), Mock.Of<IJsonSerializer>());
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
        var rng = new Random(ChaosSeed + 60);

        foreach (var vector in SqlInjectionVectors)
        {
            var query = new MessageQuery { OrderBy = vector };
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync<IMessage>(query, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.QueryAsync(query, ct));
        }

        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_'\"`$;-()[]/* \t\r\n\0";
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
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123table")]
    [InlineData("public; DROP TABLE messages")]
    [InlineData("public\"--")]
    [InlineData("my table")]
    [InlineData("table'name")]
    [InlineData("table/*comment*/")]
    [InlineData("table\0name")]
    [InlineData("table$tag$")]
    [InlineData("a.b")]
    public void ValidateSqlIdentifier_AndGetFullTableName_RejectHostileIdentifiers(string? hostile)
    {
        var options = new PostgreSqlStorageOptions { Schema = "public" };

        Assert.Throws<ArgumentException>(() => PostgreSqlStorageOptions.ValidateSqlIdentifier(hostile, "tableName"));
        Assert.Throws<ArgumentException>(() => options.GetFullTableName(hostile!));
    }

    [Theory]
    [InlineData("public")]
    [InlineData("Biz")]
    [InlineData("_my_table_1")]
    public void ValidateSqlIdentifier_AcceptsValidIdentifiers(string valid)
    {
        PostgreSqlStorageOptions.ValidateSqlIdentifier(valid, "tableName");
    }
}
