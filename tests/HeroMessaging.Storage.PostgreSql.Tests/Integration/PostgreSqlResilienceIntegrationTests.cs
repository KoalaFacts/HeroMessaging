using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Npgsql;
using Xunit;

namespace HeroMessaging.Storage.PostgreSql.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class PostgreSqlResilienceIntegrationTests : PostgreSqlIntegrationTestBase
{
    [Fact]
    public async Task MessageAndQueueStorage_RepeatedStandaloneCalls_DoNotExhaustSmallPool()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            MaxPoolSize = 5,
            Timeout = 5
        };
        var options = new PostgreSqlStorageOptions
        {
            ConnectionString = builder.ConnectionString,
            Schema = "test",
            MessagesTableName = $"msg_pool_{Guid.NewGuid():N}"[..24],
            QueueTableName = $"q_pool_{Guid.NewGuid():N}"[..24],
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var messageStorage = new PostgreSqlMessageStorage(options, TimeProvider.System, serializer);
        var queueStorage = new PostgreSqlQueueStorage(options, TimeProvider.System, serializer);
        var queueName = $"q-{Guid.NewGuid():N}";

        for (var i = 0; i < 20; i++)
        {
            var msg = new ResilienceTestMessage { Payload = $"msg-{i}" };
            var storedId = await messageStorage.StoreAsync(msg, options: null, cancellationToken: ct);
            Assert.True(await messageStorage.ExistsAsync(storedId, ct));
            _ = await messageStorage.RetrieveAsync<ResilienceTestMessage>(storedId, ct);
            Assert.True(await messageStorage.DeleteAsync(storedId, ct));

            var enqueued = await queueStorage.EnqueueAsync(queueName, msg, cancellationToken: ct);
            Assert.Equal(1, await queueStorage.GetQueueDepthAsync(queueName, ct));
            var peeked = await queueStorage.PeekAsync(queueName, 5, ct);
            var peekedMsg = Assert.IsType<ResilienceTestMessage>(Assert.Single(peeked).Message);
            Assert.Equal(msg.Payload, peekedMsg.Payload);

            var dequeued = await queueStorage.DequeueAsync(queueName, ct);
            Assert.NotNull(dequeued);
            var dequeuedMsg = Assert.IsType<ResilienceTestMessage>(dequeued.Message);
            Assert.Equal(msg.Payload, dequeuedMsg.Payload);
            Assert.True(await queueStorage.AcknowledgeAsync(queueName, enqueued.Id, ct));
        }
    }

    [Fact]
    public async Task InboxStorage_PoisonRow_IsMarkedFailedWithoutBlockingHealthySibling()
    {
        var ct = TestContext.Current.CancellationToken;
        var tableName = $"inbox_poison_{Guid.NewGuid():N}"[..24];
        var options = new PostgreSqlStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = "test",
            InboxTableName = tableName,
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var inbox = new PostgreSqlInboxStorage(options, TimeProvider.System, serializer);

        var healthy = new ResilienceTestMessage { Payload = "healthy-inbox" };
        await inbox.AddAsync(healthy, new InboxOptions { Source = "test" }, ct);

        var poisonId = $"poison-{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand($$"""
                INSERT INTO {{options.GetFullTableName(tableName)}}
                    (id, message_type, payload, source, status, received_at, require_idempotency)
                VALUES (@id, 'NonExistent.PoisonType, MissingAsm', '{}'::jsonb, 'test', 'Pending', @received_at, true)
                """, connection);
            cmd.Parameters.AddWithValue("id", poisonId);
            cmd.Parameters.AddWithValue("received_at", DateTimeOffset.UtcNow.AddMinutes(-5));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var pending = (await inbox.GetUnprocessedAsync(10, ct)).ToList();
        var returned = Assert.Single(pending);
        Assert.Equal(healthy.MessageId.ToString(), returned.Id);

        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                $"SELECT status, error FROM {options.GetFullTableName(tableName)} WHERE id = @id", connection);
            cmd.Parameters.AddWithValue("id", poisonId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("Failed", reader.GetString(0));
            Assert.False(reader.IsDBNull(1));
        }
    }

    [Fact]
    public async Task OutboxStorage_PoisonRow_IsMarkedFailedWithoutBlockingHealthySibling()
    {
        var ct = TestContext.Current.CancellationToken;
        var tableName = $"outbox_poison_{Guid.NewGuid():N}"[..24];
        var options = new PostgreSqlStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = "test",
            OutboxTableName = tableName,
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var outbox = new PostgreSqlOutboxStorage(options, TimeProvider.System, serializer);

        var healthy = new ResilienceTestMessage { Payload = "healthy-outbox" };
        var healthyEntry = await outbox.AddAsync(healthy, new OutboxOptions { Destination = "orders" }, ct);

        var poisonId = $"poison-{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand($$"""
                INSERT INTO {{options.GetFullTableName(tableName)}}
                    (id, message_type, payload, destination, status, retry_count, max_retries, created_at)
                VALUES (@id, 'NonExistent.PoisonType, MissingAsm', '{}'::jsonb, 'orders', 'Pending', 0, 3, @created_at)
                """, connection);
            cmd.Parameters.AddWithValue("id", poisonId);
            cmd.Parameters.AddWithValue("created_at", DateTimeOffset.UtcNow.AddMinutes(-5));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var claims = await outbox.ClaimExternalAsync(10, TimeSpan.FromMinutes(1), ct);
        var claim = Assert.Single(claims);
        Assert.Equal(healthyEntry.Id, claim.Entry.Id);

        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                $"SELECT status, lease_token, last_error FROM {options.GetFullTableName(tableName)} WHERE id = @id", connection);
            cmd.Parameters.AddWithValue("id", poisonId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("Failed", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.False(reader.IsDBNull(2));
        }
    }

    public sealed class ResilienceTestMessage : IMessage
    {
        public Guid MessageId { get; set; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
        public string Payload { get; set; } = string.Empty;
    }
}
