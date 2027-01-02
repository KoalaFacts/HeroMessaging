using System.Data;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Text.Json;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Microsoft.Data.SqlClient;

namespace HeroMessaging.Storage.SqlServer;

/// <summary>
/// SQL Server implementation of queue storage using pure ADO.NET
/// Provides message queueing with priority, visibility timeout, and dead letter support
/// </summary>
public class SqlServerQueueStorage : IQueueStorage
{
    private readonly SqlServerStorageOptions _options;
    private readonly SqlConnection? _sharedConnection;
    private readonly SqlTransaction? _sharedTransaction;
    private readonly string _connectionString;
    private readonly string _tableName;
    private readonly TimeProvider _timeProvider;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerQueueStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public SqlServerQueueStorage(SqlServerStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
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
    /// Initializes a new instance of the <see cref="SqlServerQueueStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerQueueStorage(SqlConnection connection, SqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
        : this(connection, transaction, timeProvider, jsonSerializer, DefaultMessageTypeResolver.Instance)
    {
    }

    internal SqlServerQueueStorage(SqlConnection connection, SqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;
        _connectionString = connection.ConnectionString;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));

        // Use default options when using shared connection
        _options = new SqlServerStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.QueueTableName);

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    private async Task<SqlConnection> GetConnectionAsync()
    {
        if (_sharedConnection != null)
        {
            return _sharedConnection;
        }

        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private SqlTransaction? GetTransaction()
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
            await InitializeDatabase().ConfigureAwait(false);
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

    private async Task InitializeDatabase()
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        // Create schema if it doesn't exist (safe under concurrent initialization)
        if (!string.IsNullOrEmpty(_options.Schema) && _options.Schema != "dbo")
        {
            var createSchemaSql = $"""
                BEGIN TRY
                    IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = @SchemaName)
                    BEGIN
                        EXEC('CREATE SCHEMA [{_options.Schema}]')
                    END
                END TRY
                BEGIN CATCH
                    IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = @SchemaName)
                        THROW;
                END CATCH
                """;

            using var schemaCommand = new SqlCommand(createSchemaSql, connection);
            schemaCommand.Parameters.AddWithValue("@SchemaName", _options.Schema);
            await schemaCommand.ExecuteNonQueryAsync();
        }

        var createTableSql = $"""
            IF NOT EXISTS (SELECT * FROM sys.tables t
                          JOIN sys.schemas s ON t.schema_id = s.schema_id
                          WHERE s.name = '{_options.Schema}' AND t.name = '{_options.QueueTableName}')
            BEGIN
                CREATE TABLE {_tableName} (
                    Id NVARCHAR(100) PRIMARY KEY,
                    QueueName NVARCHAR(200) NOT NULL,
                    MessageType NVARCHAR(500) NOT NULL,
                    Payload NVARCHAR(MAX) NOT NULL,
                    Priority INT NOT NULL DEFAULT 0,
                    EnqueuedAt DATETIMEOFFSET NOT NULL,
                    VisibleAt DATETIMEOFFSET NULL,
                    DequeueCount INT NOT NULL DEFAULT 0,
                    DelayMinutes INT NULL,
                    Acknowledged BIT NOT NULL DEFAULT 0,
                    INDEX IX_{_options.QueueTableName}_QueueName (QueueName),
                    INDEX IX_{_options.QueueTableName}_Priority (QueueName, Priority DESC, EnqueuedAt),
                    INDEX IX_{_options.QueueTableName}_VisibleAt (QueueName, VisibleAt, Acknowledged)
                )
            END
            """;

        using var command = new SqlCommand(createTableSql, connection);
        await command.ExecuteNonQueryAsync();
    }
    /// <summary>
    /// Executes enqueue async.
    /// </summary>

    public async Task<QueueEntry> EnqueueAsync(string queueName, IMessage message, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var entryId = Guid.NewGuid().ToString();
            var now = _timeProvider.GetUtcNow();
            var visibleAt = options?.Delay.HasValue == true
                ? now.Add(options.Delay.Value)
                : now;

            var sql = $"""
                INSERT INTO {_tableName} (Id, QueueName, MessageType, Payload, Priority, EnqueuedAt, VisibleAt, DelayMinutes)
                VALUES (@Id, @QueueName, @MessageType, @Payload, @Priority, @EnqueuedAt, @VisibleAt, @DelayMinutes)
                """;

            var messageType = message.GetType();
            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;
            command.Parameters.Add("@MessageType", SqlDbType.NVarChar, 500).Value = messageType.AssemblyQualifiedName ?? messageType.FullName ?? "Unknown";
            command.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = _jsonSerializer.SerializeToString(message, messageType, _jsonOptions);
            command.Parameters.Add("@Priority", SqlDbType.Int).Value = options?.Priority ?? 0;
            command.Parameters.Add("@EnqueuedAt", SqlDbType.DateTimeOffset).Value = now;
            command.Parameters.Add("@VisibleAt", SqlDbType.DateTimeOffset).Value = visibleAt;
            command.Parameters.Add("@DelayMinutes", SqlDbType.Int).Value = (object?)options?.Delay?.TotalMinutes ?? DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken);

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
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes dequeue async.
    /// </summary>

    public async Task<QueueEntry?> DequeueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();

            // Use a transaction to ensure atomic dequeue
            var localTransaction = transaction ?? connection.BeginTransaction(IsolationLevel.ReadCommitted);
            var committed = false;

            try
            {
                // Find the highest priority message that is visible
                var selectSql = $"""
                    SELECT TOP 1 Id, MessageType, Payload, Priority, EnqueuedAt, VisibleAt, DequeueCount, DelayMinutes
                    FROM {_tableName} WITH (UPDLOCK, READPAST)
                    WHERE QueueName = @QueueName
                    AND Acknowledged = 0
                    AND (VisibleAt IS NULL OR VisibleAt <= @Now)
                    ORDER BY Priority DESC, EnqueuedAt ASC
                    """;

                using var selectCommand = new SqlCommand(selectSql, connection, localTransaction);
                selectCommand.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;
                selectCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;

                using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await SqlServerCompat.CloseAsync(reader);
                    if (transaction == null) localTransaction.Rollback();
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

                await SqlServerCompat.CloseAsync(reader);

                // Update dequeue count and visibility timeout
                var updateSql = $"""
                    UPDATE {_tableName}
                    SET DequeueCount = DequeueCount + 1,
                        VisibleAt = DATEADD(MINUTE, 5, @Now)
                    WHERE Id = @Id
                    """;

                using var updateCommand = new SqlCommand(updateSql, connection, localTransaction);
                updateCommand.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;
                updateCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;

                await updateCommand.ExecuteNonQueryAsync(cancellationToken);

                if (transaction == null)
                {
                    localTransaction.Commit();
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
                if (transaction == null && !committed) localTransaction.Rollback();
                throw;
            }
            finally
            {
                if (transaction == null)
                    localTransaction.Dispose();
            }
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes peek async.
    /// </summary>

    public async Task<IEnumerable<QueueEntry>> PeekAsync(string queueName, int count = 1, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();

            var sql = $"""
                SELECT TOP (@Count) Id, MessageType, Payload, Priority, EnqueuedAt, VisibleAt, DequeueCount, DelayMinutes
                FROM {_tableName}
                WHERE QueueName = @QueueName
                AND Acknowledged = 0
                AND (VisibleAt IS NULL OR VisibleAt <= @Now)
                ORDER BY Priority DESC, EnqueuedAt ASC
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;
            command.Parameters.Add("@Count", SqlDbType.Int).Value = count;
            command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;

            var entries = new List<QueueEntry>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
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
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes acknowledge async.
    /// </summary>

    public async Task<bool> AcknowledgeAsync(string queueName, string entryId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET Acknowledged = 1
                WHERE Id = @Id AND QueueName = @QueueName
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes reject async.
    /// </summary>

    public async Task<bool> RejectAsync(string queueName, string entryId, bool requeue = false, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            if (requeue)
            {
                // Make the message visible again immediately
                var sql = $"""
                    UPDATE {_tableName}
                    SET VisibleAt = @Now
                    WHERE Id = @Id AND QueueName = @QueueName
                    """;

                using var command = new SqlCommand(sql, connection, transaction);
                command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;
                command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;
                command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();

                var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
                return rowsAffected > 0;
            }
            else
            {
                // Delete the message
                var sql = $"""
                    DELETE FROM {_tableName}
                    WHERE Id = @Id AND QueueName = @QueueName
                    """;

                using var command = new SqlCommand(sql, connection, transaction);
                command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;
                command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;

                var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
                return rowsAffected > 0;
            }
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get queue depth async.
    /// </summary>

    public async Task<long> GetQueueDepthAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT COUNT(1)
                FROM {_tableName}
                WHERE QueueName = @QueueName
                AND Acknowledged = 0
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;

            var count = (int)await command.ExecuteScalarAsync(cancellationToken);
            return count;
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes create queue async.
    /// </summary>

    public async Task<bool> CreateQueueAsync(string queueName, QueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        // In SQL Server implementation, queues are created implicitly when messages are enqueued
        // This is a no-op but returns true to indicate success
        await Task.CompletedTask;
        return true;
    }
    /// <summary>
    /// Executes delete queue async.
    /// </summary>

    public async Task<bool> DeleteQueueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                DELETE FROM {_tableName}
                WHERE QueueName = @QueueName
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;

            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get queues async.
    /// </summary>

    public async Task<IEnumerable<string>> GetQueuesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT DISTINCT QueueName
                FROM {_tableName}
                ORDER BY QueueName
                """;

            using var command = new SqlCommand(sql, connection, transaction);

            var queues = new List<string>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                queues.Add(reader.GetString(0));
            }

            return queues;
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes queue exists async.
    /// </summary>

    public async Task<bool> QueueExistsAsync(string queueName, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await GetConnectionAsync();
        var transaction = GetTransaction();

        try
        {

            var sql = $"""
                SELECT COUNT(1)
                FROM {_tableName}
                WHERE QueueName = @QueueName
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@QueueName", SqlDbType.NVarChar, 200).Value = queueName;

            var count = (int)await command.ExecuteScalarAsync(cancellationToken);
            return count > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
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
