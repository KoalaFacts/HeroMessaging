using System.Data;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Text.Json;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Npgsql;

namespace HeroMessaging.Storage.PostgreSql;

/// <summary>
/// PostgreSQL implementation of queue storage using pure ADO.NET
/// Provides message queueing with priority, visibility timeout, and dead letter support
/// </summary>
public class PostgreSqlQueueStorage : IQueueStorage
{
    private readonly PostgreSqlStorageOptions _options;
    private readonly NpgsqlConnection? _sharedConnection;
    private readonly NpgsqlTransaction? _sharedTransaction;
    private readonly string _connectionString;
    private readonly string _tableName;
    private readonly TimeProvider _timeProvider;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlQueueStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public PostgreSqlQueueStorage(PostgreSqlStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionString = options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null");
        _tableName = _options.GetFullTableName(_options.QueueTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = options.MessageTypeResolver ?? DefaultMessageTypeResolver.Instance;

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlQueueStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public PostgreSqlQueueStorage(NpgsqlConnection connection, NpgsqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
        : this(connection, transaction, timeProvider, jsonSerializer, DefaultMessageTypeResolver.Instance)
    {
    }

    internal PostgreSqlQueueStorage(NpgsqlConnection connection, NpgsqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;
        _connectionString = connection.ConnectionString ?? string.Empty;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));

        // Use default options when using shared connection
        _options = new PostgreSqlStorageOptions { ConnectionString = connection.ConnectionString! };
        _tableName = _options.GetFullTableName(_options.QueueTableName);

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    private async Task<NpgsqlConnection> GetConnectionAsync()
    {
        if (_sharedConnection != null)
        {
            return _sharedConnection;
        }

        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private NpgsqlTransaction? GetTransaction()
    {
        return _sharedTransaction;
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized || !_options.AutoCreateTables) return;

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await InitializeDatabase(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }
    /// <summary>
    /// Executes initialize database.
    /// </summary>

    private async Task InitializeDatabase(CancellationToken cancellationToken)
    {
        if (_sharedConnection != null)
        {
            // An open connection's ConnectionString no longer carries its password, so the schema cannot be
            // created on a new connection. Use the shared connection, and skip the DDL when the table is
            // complete so no table lock is held for the rest of the business transaction.
            string[] indexes = [.. new[] { "queue_name", "priority", "visible_at" }
                .Select(suffix => $"idx_{_options.QueueTableName}_{suffix}".ToLowerInvariant())];
            if (await PostgreSqlSchemaCatalog.TableAndIndexesExistAsync(_sharedConnection, _sharedTransaction, _tableName, indexes, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await CreateSchemaAsync(_sharedConnection, _sharedTransaction, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await CreateSchemaAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task CreateSchemaAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        // Create schema if it doesn't exist
        if (!string.IsNullOrEmpty(_options.Schema) && _options.Schema != "public")
        {
            var createSchemaSql = $"CREATE SCHEMA IF NOT EXISTS {_options.Schema}";

            using var schemaCommand = new NpgsqlCommand(createSchemaSql, connection, transaction);
            await schemaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var createTableSql = $"""
            CREATE TABLE IF NOT EXISTS {_tableName} (
                id VARCHAR(100) PRIMARY KEY,
                queue_name VARCHAR(200) NOT NULL,
                message_type VARCHAR(500) NOT NULL,
                payload JSONB NOT NULL,
                priority INTEGER NOT NULL DEFAULT 0,
                enqueued_at TIMESTAMPTZ NOT NULL,
                visible_at TIMESTAMPTZ,
                dequeue_count INTEGER NOT NULL DEFAULT 0,
                delay_minutes INTEGER,
                acknowledged BOOLEAN NOT NULL DEFAULT false
            );

            CREATE INDEX IF NOT EXISTS idx_{_options.QueueTableName}_queue_name ON {_tableName}(queue_name);
            CREATE INDEX IF NOT EXISTS idx_{_options.QueueTableName}_priority ON {_tableName}(queue_name, priority DESC, enqueued_at);
            CREATE INDEX IF NOT EXISTS idx_{_options.QueueTableName}_visible_at ON {_tableName}(queue_name, visible_at, acknowledged) WHERE acknowledged = false;
            """;

        using var command = new NpgsqlCommand(createTableSql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// Executes enqueue async.
    /// </summary>

    public async Task<QueueEntry> EnqueueAsync(string queueName, IMessage message, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var entryId = Guid.NewGuid().ToString();
            var now = _timeProvider.GetUtcNow();
            var visibleAt = options?.Delay.HasValue == true
                ? now.Add(options.Delay.Value)
                : now;

            var sql = $"""
                INSERT INTO {_tableName} (id, queue_name, message_type, payload, priority, enqueued_at, visible_at, delay_minutes)
                VALUES (@id, @queue_name, @message_type, @payload::jsonb, @priority, @enqueued_at, @visible_at, @delay_minutes)
                """;

            var messageType = message.GetType();
            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", entryId);
            command.Parameters.AddWithValue("queue_name", queueName);
            command.Parameters.AddWithValue("message_type", messageType.AssemblyQualifiedName ?? messageType.FullName ?? "Unknown");
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, messageType, _jsonOptions));
            command.Parameters.AddWithValue("priority", options?.Priority ?? 0);
            command.Parameters.AddWithValue("enqueued_at", now);
            command.Parameters.AddWithValue("visible_at", visibleAt);
            command.Parameters.AddWithValue("delay_minutes", (object?)options?.Delay?.TotalMinutes ?? DBNull.Value);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return new QueueEntry
            {
                Id = entryId,
                Message = message,
                Options = options ?? new EnqueueOptions(),
                EnqueuedAt = now,
                VisibleAt = visibleAt,
                DequeueCount = 0
            };
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes dequeue async.
    /// </summary>

    public async Task<QueueEntry?> DequeueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();

            // Use a transaction to ensure atomic dequeue
            var localTransaction = transaction ?? await PostgreSqlCompat.BeginTransactionAsync(connection, IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            var committed = false;

            try
            {
                // Find the highest priority message that is visible using FOR UPDATE SKIP LOCKED
                var selectSql = $"""
                    SELECT id, message_type, payload, priority, enqueued_at, visible_at, dequeue_count, delay_minutes
                    FROM {_tableName}
                    WHERE queue_name = @queue_name
                    AND acknowledged = false
                    AND (visible_at IS NULL OR visible_at <= @now)
                    ORDER BY priority DESC, enqueued_at ASC
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                    """;

                using var selectCommand = new NpgsqlCommand(selectSql, connection, localTransaction);
                selectCommand.Parameters.AddWithValue("queue_name", queueName);
                selectCommand.Parameters.AddWithValue("now", now);

                using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    await reader.CloseAsync().ConfigureAwait(false);
                    if (transaction == null) await localTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }

                var entryId = reader.GetString(0);
                var messageType = reader.GetString(1);
                var payload = reader.GetString(2);
                var priority = reader.GetInt32(3);
                var enqueuedAt = reader.GetFieldValue<DateTimeOffset>(4);
                var visibleAt = reader.IsDBNull(5) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(5);
                var dequeueCount = reader.GetInt32(6);
                var delayMinutes = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);

                await reader.CloseAsync().ConfigureAwait(false);

                // Update dequeue count and visibility timeout
                var updateSql = $"""
                    UPDATE {_tableName}
                    SET dequeue_count = dequeue_count + 1,
                        visible_at = @visible_at
                    WHERE id = @id
                    """;

                using var updateCommand = new NpgsqlCommand(updateSql, connection, localTransaction);
                updateCommand.Parameters.AddWithValue("id", entryId);
                updateCommand.Parameters.AddWithValue("visible_at", now.AddMinutes(5));

                await updateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                if (transaction == null)
                {
                    await localTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    committed = true;
                }

                var message = DeserializeMessage(messageType, payload);

                return new QueueEntry
                {
                    Id = entryId,
                    Message = message,
                    Options = new EnqueueOptions
                    {
                        Priority = priority,
                        Delay = delayMinutes.HasValue ? TimeSpan.FromMinutes(delayMinutes.Value) : null
                    },
                    EnqueuedAt = enqueuedAt,
                    VisibleAt = visibleAt,
                    DequeueCount = dequeueCount + 1
                };
            }
            catch
            {
                if (transaction == null && !committed) await localTransaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (transaction == null)
                    await localTransaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes peek async.
    /// </summary>

    public async Task<IEnumerable<QueueEntry>> PeekAsync(string queueName, int count = 1, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();

            var sql = $"""
                SELECT id, message_type, payload, priority, enqueued_at, visible_at, dequeue_count, delay_minutes
                FROM {_tableName}
                WHERE queue_name = @queue_name
                AND acknowledged = false
                AND (visible_at IS NULL OR visible_at <= @now)
                ORDER BY priority DESC, enqueued_at ASC
                LIMIT @count
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("queue_name", queueName);
            command.Parameters.AddWithValue("count", count);
            command.Parameters.AddWithValue("now", now);

            var entries = new List<QueueEntry>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var entryId = reader.GetString(0);
                var messageType = reader.GetString(1);
                var payload = reader.GetString(2);
                var priority = reader.GetInt32(3);
                var enqueuedAt = reader.GetFieldValue<DateTimeOffset>(4);
                var visibleAt = reader.IsDBNull(5) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(5);
                var dequeueCount = reader.GetInt32(6);
                var delayMinutes = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);

                IMessage message;
                try
                {
                    message = DeserializeMessage(messageType, payload);
                }
                catch
                {
                    // Skip corrupt or unresolvable rows so healthy queued messages can still be peeked.
                    continue;
                }

                entries.Add(new QueueEntry
                {
                    Id = entryId,
                    Message = message,
                    Options = new EnqueueOptions
                    {
                        Priority = priority,
                        Delay = delayMinutes.HasValue ? TimeSpan.FromMinutes(delayMinutes.Value) : null
                    },
                    EnqueuedAt = enqueuedAt,
                    VisibleAt = visibleAt,
                    DequeueCount = dequeueCount
                });
            }

            return entries;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes acknowledge async.
    /// </summary>

    public async Task<bool> AcknowledgeAsync(string queueName, string entryId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET acknowledged = true
                WHERE id = @id AND queue_name = @queue_name
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", entryId);
            command.Parameters.AddWithValue("queue_name", queueName);

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return rowsAffected > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes reject async.
    /// </summary>

    public async Task<bool> RejectAsync(string queueName, string entryId, bool requeue = false, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            if (requeue)
            {
                // Make the message visible again immediately
                var sql = $"""
                    UPDATE {_tableName}
                    SET visible_at = @now
                    WHERE id = @id AND queue_name = @queue_name
                    """;

                using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("id", entryId);
                command.Parameters.AddWithValue("queue_name", queueName);
                command.Parameters.AddWithValue("now", _timeProvider.GetUtcNow());

                var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return rowsAffected > 0;
            }
            else
            {
                // Delete the message
                var sql = $"""
                    DELETE FROM {_tableName}
                    WHERE id = @id AND queue_name = @queue_name
                    """;

                using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("id", entryId);
                command.Parameters.AddWithValue("queue_name", queueName);

                var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return rowsAffected > 0;
            }
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get queue depth async.
    /// </summary>

    public async Task<long> GetQueueDepthAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT COUNT(1)
                FROM {_tableName}
                WHERE queue_name = @queue_name
                AND acknowledged = false
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("queue_name", queueName);

            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            return count;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes create queue async.
    /// </summary>

    public async Task<bool> CreateQueueAsync(string queueName, QueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        // In PostgreSQL implementation, queues are created implicitly when messages are enqueued
        // Ensure tables exist
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
    /// <summary>
    /// Executes delete queue async.
    /// </summary>

    public async Task<bool> DeleteQueueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                DELETE FROM {_tableName}
                WHERE queue_name = @queue_name
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("queue_name", queueName);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get queues async.
    /// </summary>

    public async Task<IEnumerable<string>> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT DISTINCT queue_name
                FROM {_tableName}
                ORDER BY queue_name
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);

            var queues = new List<string>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                queues.Add(reader.GetString(0));
            }

            return queues;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes queue exists async.
    /// </summary>

    public async Task<bool> QueueExistsAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT COUNT(1)
                FROM {_tableName}
                WHERE queue_name = @queue_name
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("queue_name", queueName);

            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            return count > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IMessage DeserializeMessage(string messageTypeName, string payload)
    {
        var messageType = _typeResolver.Resolve(messageTypeName)
            ?? throw new InvalidOperationException($"Unable to resolve queue message type: {messageTypeName}");
        return _jsonSerializer.DeserializeFromString(payload, messageType, _jsonOptions) as IMessage
            ?? throw new InvalidOperationException($"Unable to deserialize queue message type: {messageTypeName}");
    }
}
