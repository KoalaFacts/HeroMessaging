using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Microsoft.Data.SqlClient;
using Xunit;

namespace HeroMessaging.Storage.SqlServer.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class SqlServerResilienceIntegrationTests : SqlServerIntegrationTestBase
{
    [Fact]
    public async Task QueueStorage_RepeatedStandaloneCalls_DoNotExhaustSmallPool()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = new SqlConnectionStringBuilder(ConnectionString)
        {
            MaxPoolSize = 5,
            ConnectTimeout = 5
        };
        var options = new SqlServerStorageOptions
        {
            ConnectionString = builder.ConnectionString,
            Schema = "test",
            QueueTableName = $"q_pool_{Guid.NewGuid():N}"[..24],
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var queueStorage = new SqlServerQueueStorage(options, TimeProvider.System, serializer);
        var queueName = $"q-{Guid.NewGuid():N}";

        for (var i = 0; i < 20; i++)
        {
            var msg = new SqlResilienceTestMessage { Payload = $"msg-{i}" };
            var enqueued = await queueStorage.EnqueueAsync(queueName, msg, cancellationToken: ct);
            Assert.Equal(1, await queueStorage.GetQueueDepthAsync(queueName, ct));
            var peeked = await queueStorage.PeekAsync(queueName, 5, ct);
            var peekedMsg = Assert.IsType<SqlResilienceTestMessage>(Assert.Single(peeked).Message);
            Assert.Equal(msg.Payload, peekedMsg.Payload);

            var dequeued = await queueStorage.DequeueAsync(queueName, ct);
            Assert.NotNull(dequeued);
            var dequeuedMsg = Assert.IsType<SqlResilienceTestMessage>(dequeued.Message);
            Assert.Equal(msg.Payload, dequeuedMsg.Payload);
            Assert.True(await queueStorage.AcknowledgeAsync(queueName, enqueued.Id, ct));
        }
    }

    [Fact]
    public async Task InboxStorage_PoisonRow_IsMarkedFailedWithoutBlockingHealthySibling()
    {
        var ct = TestContext.Current.CancellationToken;
        var tableName = $"inbox_poison_{Guid.NewGuid():N}"[..24];
        var options = new SqlServerStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = "test",
            InboxTableName = tableName,
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var inbox = new SqlServerInboxStorage(options, TimeProvider.System, serializer);

        var healthy = new SqlResilienceTestMessage { Payload = "healthy-inbox" };
        await inbox.AddAsync(healthy, new InboxOptions { Source = "test" }, ct);

        var poisonId = $"poison-{Guid.NewGuid():N}";
        using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            using var cmd = new SqlCommand($$"""
                INSERT INTO {{options.GetFullTableName(tableName)}}
                    (Id, MessageType, Payload, Source, Status, ReceivedAt, RequireIdempotency)
                VALUES (@Id, 'NonExistent.PoisonType, MissingAsm', N'{}', 'test', 'Pending', @ReceivedAt, 1)
                """, connection);
            cmd.Parameters.AddWithValue("@Id", poisonId);
            cmd.Parameters.AddWithValue("@ReceivedAt", DateTimeOffset.UtcNow.AddMinutes(-5));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var pending = (await inbox.GetUnprocessedAsync(10, ct)).ToList();
        var returned = Assert.Single(pending);
        Assert.Equal(healthy.MessageId.ToString(), returned.Id);

        using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            using var cmd = new SqlCommand(
                $"SELECT Status, Error FROM {options.GetFullTableName(tableName)} WHERE Id = @Id", connection);
            cmd.Parameters.AddWithValue("@Id", poisonId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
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
        var options = new SqlServerStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = "test",
            OutboxTableName = tableName,
            AutoCreateTables = true
        };
        var serializer = new DefaultJsonSerializer(new DefaultBufferPoolManager());
        var outbox = new SqlServerOutboxStorage(options, TimeProvider.System, serializer);

        var healthy = new SqlResilienceTestMessage { Payload = "healthy-outbox" };
        var healthyEntry = await outbox.AddAsync(healthy, new OutboxOptions(), ct);

        var poisonId = $"poison-{Guid.NewGuid():N}";
        using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            using var cmd = new SqlCommand($$"""
                INSERT INTO {{options.GetFullTableName(tableName)}}
                    (Id, MessagePayload, MessageType, Status, RetryCount, CreatedAt)
                VALUES (@Id, N'{}', 'NonExistent.PoisonType, MissingAsm', @PendingStatus, 0, @CreatedAt)
                """, connection);
            cmd.Parameters.AddWithValue("@Id", poisonId);
            cmd.Parameters.AddWithValue("@PendingStatus", (int)OutboxStatus.Pending);
            cmd.Parameters.AddWithValue("@CreatedAt", DateTimeOffset.UtcNow.AddMinutes(-5));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var pending = (await outbox.GetPendingAsync(10, ct)).ToList();
        var returned = Assert.Single(pending);
        Assert.Equal(healthyEntry.Id, returned.Id);

        using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            using var cmd = new SqlCommand(
                $"SELECT Status, LastError FROM {options.GetFullTableName(tableName)} WHERE Id = @Id", connection);
            cmd.Parameters.AddWithValue("@Id", poisonId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal((int)OutboxStatus.Failed, reader.GetInt32(0));
            Assert.False(reader.IsDBNull(1));
        }
    }

    public sealed class SqlResilienceTestMessage : IMessage
    {
        public Guid MessageId { get; set; } = Guid.NewGuid();
        public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
        public string? CorrelationId { get; set; }
        public string? CausationId { get; set; }
        public Dictionary<string, object>? Metadata { get; set; }
        public string Payload { get; set; } = string.Empty;
    }
}
