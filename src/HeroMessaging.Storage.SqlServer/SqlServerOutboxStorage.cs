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
/// SQL Server implementation of outbox pattern storage using pure ADO.NET with configurable schema/table
/// </summary>
public class SqlServerOutboxStorage : IOutboxStorage
{
    private readonly SqlServerStorageOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly string _tableName;
    private readonly SqlConnection? _sharedConnection;
    private readonly SqlTransaction? _sharedTransaction;
    private readonly TimeProvider _timeProvider;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerOutboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public SqlServerOutboxStorage(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer)
        : this(options, timeProvider, jsonSerializer, typeResolver: null)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    internal SqlServerOutboxStorage(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver? typeResolver)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = options.MessageTypeResolver ?? typeResolver ?? DefaultMessageTypeResolver.Instance;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    internal static SqlServerOutboxStorage CreateAot(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver) =>
        new(options, timeProvider, jsonSerializer, typeResolver, aotMarker: true);

    private SqlServerOutboxStorage(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver,
        bool aotMarker)
    {
        _ = aotMarker;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    /// <summary>
    /// Constructor for transaction-aware operations with shared connection and transaction
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerOutboxStorage(
        SqlConnection connection,
        SqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;

        // Use default options when using shared connection
        _options = new SqlServerStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = DefaultMessageTypeResolver.Instance;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    /// <summary>
    /// NativeAOT-compatible constructor for transaction-aware operations with explicit message type resolver.
    /// </summary>
    public SqlServerOutboxStorage(
        SqlConnection connection,
        SqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;
        _options = new SqlServerStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    /// <summary>
    /// Constructor with connection string for transaction-aware operations
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerOutboxStorage(
        string connectionString,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer)
    {
        if (string.IsNullOrEmpty(connectionString))
            throw new ArgumentException("Connection string cannot be null or empty", nameof(connectionString));

        _options = new SqlServerStorageOptions { ConnectionString = connectionString };
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = DefaultMessageTypeResolver.Instance;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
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
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync();

        // Create schema if it doesn't exist (safe under concurrent initialization)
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

        using (var schemaCommand = new SqlCommand(createSchemaSql, connection))
        {
            schemaCommand.CommandTimeout = _options.CommandTimeout;
            schemaCommand.Parameters.AddWithValue("@SchemaName", _options.Schema);
            await schemaCommand.ExecuteNonQueryAsync();
        }

        // Create table with configurable name
        var createTableSql = $"""
            IF NOT EXISTS (SELECT * FROM sys.tables t 
                          JOIN sys.schemas s ON t.schema_id = s.schema_id 
                          WHERE s.name = '{_options.Schema}' AND t.name = '{_options.OutboxTableName}')
            BEGIN
                CREATE TABLE {_tableName} (
                    Id NVARCHAR(100) PRIMARY KEY,
                    MessagePayload NVARCHAR(MAX) NOT NULL,
                    MessageType NVARCHAR(500) NOT NULL,
                    Status INT NOT NULL DEFAULT 0,
                    RetryCount INT NOT NULL DEFAULT 0,
                    CreatedAt DATETIMEOFFSET NOT NULL,
                    ProcessedAt DATETIMEOFFSET NULL,
                    NextRetryAt DATETIMEOFFSET NULL,
                    LastError NVARCHAR(MAX) NULL,
                    INDEX IX_{_options.OutboxTableName}_Status_NextRetry (Status, NextRetryAt),
                    INDEX IX_{_options.OutboxTableName}_ProcessedAt (ProcessedAt)
                )
            END
            """;

        using var command = new SqlCommand(createTableSql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        await command.ExecuteNonQueryAsync();
    }
    /// <summary>
    /// Executes add async.
    /// </summary>

    public async Task<OutboxEntry> AddAsync(IMessage message, OutboxOptions options, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var entry = new OutboxEntry
        {
            Id = Guid.NewGuid().ToString(),
            Message = message,
            Options = options,
            Status = OutboxStatus.Pending,
            RetryCount = 0,
            CreatedAt = _timeProvider.GetUtcNow(),
            NextRetryAt = null
        };

        var connection = _sharedConnection ?? new SqlConnection(_options.ConnectionString);
        var shouldDisposeConnection = _sharedConnection == null;

        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
            }

            var sql = $"""
                INSERT INTO {_tableName} (Id, MessagePayload, MessageType, Status, RetryCount, CreatedAt, NextRetryAt)
                VALUES (@Id, @MessagePayload, @MessageType, @Status, @RetryCount, @CreatedAt, @NextRetryAt)
                """;

            var messageType = message.GetType();
            using var command = new SqlCommand(sql, connection, _sharedTransaction);
            command.CommandTimeout = _options.CommandTimeout;
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entry.Id;
            command.Parameters.Add("@MessagePayload", SqlDbType.NVarChar, -1).Value = _jsonSerializer.SerializeToString(message, messageType, _jsonOptions);
            command.Parameters.Add("@MessageType", SqlDbType.NVarChar, 500).Value = messageType.AssemblyQualifiedName ?? messageType.FullName ?? "Unknown";
            command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)entry.Status;
            command.Parameters.Add("@RetryCount", SqlDbType.Int).Value = entry.RetryCount;
            command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = entry.CreatedAt;
            command.Parameters.Add("@NextRetryAt", SqlDbType.DateTimeOffset).Value = (object?)entry.NextRetryAt ?? DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken);
            return entry;
        }
        finally
        {
            if (shouldDisposeConnection)
            {
                connection?.Dispose();
            }
        }
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public async Task<IEnumerable<OutboxEntry>> GetPendingAsync(OutboxQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        using var transaction = await SqlServerCompat.BeginTransactionAsync(connection, cancellationToken);

        var sql = $"SELECT TOP(@Limit) * FROM {_tableName} WHERE 1=1";

        if (query.Status.HasValue)
        {
            sql += " AND Status = @Status";
        }
        else
        {
            sql += " AND Status = 0"; // Pending
        }

        sql += " AND (NextRetryAt IS NULL OR NextRetryAt <= @Now)";

        if (query.OlderThan.HasValue)
        {
            sql += " AND CreatedAt < @OlderThan";
        }

        if (query.NewerThan.HasValue)
        {
            sql += " AND CreatedAt > @NewerThan";
        }

        sql += " ORDER BY Priority DESC, CreatedAt ASC";

        using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@Limit", query.Limit);
        command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();

        if (query.Status.HasValue)
        {
            command.Parameters.AddWithValue("@Status", (int)query.Status.Value);
        }

        if (query.OlderThan.HasValue)
        {
            command.Parameters.AddWithValue("@OlderThan", query.OlderThan.Value);
        }

        if (query.NewerThan.HasValue)
        {
            command.Parameters.AddWithValue("@NewerThan", query.NewerThan.Value);
        }

        var entries = new List<OutboxEntry>();
        List<(string Id, string Error)>? poisonRows = null;

        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetString(reader.GetOrdinal("Id"));
                try
                {
                    var entry = MapToEntry(reader);
                    if (entry.Message is null)
                    {
                        (poisonRows ??= []).Add((id, $"Unable to resolve or deserialize outbox message type: {reader.GetString(reader.GetOrdinal("MessageType"))}"));
                        continue;
                    }
                    entries.Add(entry);
                }
                catch (Exception ex)
                {
                    (poisonRows ??= []).Add((id, ex.Message));
                }
            }
        }

        if (poisonRows is not null)
        {
            var failSql = $"""
                UPDATE {_tableName}
                SET Status = @FailedStatus, LastError = @Error
                WHERE Id = @Id AND Status = @PendingStatus
                """;
            foreach (var (poisonId, poisonError) in poisonRows)
            {
                using var failCommand = new SqlCommand(failSql, connection, transaction);
                failCommand.CommandTimeout = _options.CommandTimeout;
                failCommand.Parameters.Add("@FailedStatus", SqlDbType.Int).Value = (int)OutboxStatus.Failed;
                failCommand.Parameters.Add("@PendingStatus", SqlDbType.Int).Value = (int)OutboxStatus.Pending;
                failCommand.Parameters.Add("@Error", SqlDbType.NVarChar, -1).Value = poisonError;
                failCommand.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = poisonId;
                await failCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await SqlServerCompat.CommitAsync(transaction, cancellationToken);
        return entries;
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public async Task<IEnumerable<OutboxEntry>> GetPendingAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        using var transaction = await SqlServerCompat.BeginTransactionAsync(connection, cancellationToken);

        // Select and lock messages for processing
        var selectSql = $"""
            SELECT TOP(@Limit) 
                Id, MessagePayload, MessageType, Status, RetryCount, CreatedAt, ProcessedAt, NextRetryAt, LastError
            FROM {_tableName} WITH (UPDLOCK, READPAST)
            WHERE Status = @PendingStatus AND (NextRetryAt IS NULL OR NextRetryAt <= @Now)
            ORDER BY CreatedAt
            """;

        var entries = new List<OutboxEntry>();
        var messageIds = new List<string>();
        List<(string Id, string Error)>? poisonRows = null;

        using (var selectCommand = new SqlCommand(selectSql, connection, transaction))
        {
            selectCommand.CommandTimeout = _options.CommandTimeout;
            selectCommand.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
            selectCommand.Parameters.Add("@PendingStatus", SqlDbType.Int).Value = (int)OutboxStatus.Pending;
            selectCommand.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();

            using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetString(0);
                var messagePayload = reader.GetString(1);
                var messageType = reader.GetString(2);

                IMessage? message = null;
                string? poisonError = null;
                try
                {
                    var type = _typeResolver.Resolve(messageType);
                    if (type is null)
                    {
                        poisonError = $"Unable to resolve outbox message type: {messageType}";
                    }
                    else
                    {
                        message = _jsonSerializer.DeserializeFromString(messagePayload, type, _jsonOptions) as IMessage;
                        if (message is null)
                        {
                            poisonError = $"Unable to deserialize outbox message type: {messageType}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    poisonError = ex.Message;
                }

                if (message is null)
                {
                    (poisonRows ??= []).Add((id, poisonError ?? $"Unable to deserialize outbox message type: {messageType}"));
                    continue;
                }

                messageIds.Add(id);
                entries.Add(new OutboxEntry
                {
                    Id = id,
                    Message = message,
                    Options = new OutboxOptions(),
                    Status = (OutboxStatus)reader.GetInt32(3),
                    RetryCount = reader.GetInt32(4),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(5),
                    ProcessedAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    NextRetryAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                    LastError = reader.IsDBNull(8) ? null : reader.GetString(8)
                });
            }
        }

        if (poisonRows is not null)
        {
            var failSql = $"""
                UPDATE {_tableName}
                SET Status = @FailedStatus, LastError = @Error
                WHERE Id = @Id AND Status = @PendingStatus
                """;
            foreach (var (poisonId, poisonError) in poisonRows)
            {
                using var failCommand = new SqlCommand(failSql, connection, transaction);
                failCommand.CommandTimeout = _options.CommandTimeout;
                failCommand.Parameters.Add("@FailedStatus", SqlDbType.Int).Value = (int)OutboxStatus.Failed;
                failCommand.Parameters.Add("@PendingStatus", SqlDbType.Int).Value = (int)OutboxStatus.Pending;
                failCommand.Parameters.Add("@Error", SqlDbType.NVarChar, -1).Value = poisonError;
                failCommand.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = poisonId;
                await failCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (messageIds.Any())
        {
            // Mark selected messages as processing
            var updateSql = $"""
                UPDATE {_tableName}
                SET Status = @ProcessingStatus 
                WHERE Id IN (SELECT value FROM STRING_SPLIT(@Ids, ','))
                """;

            using var updateCommand = new SqlCommand(updateSql, connection, transaction);
            updateCommand.CommandTimeout = _options.CommandTimeout;
            updateCommand.Parameters.Add("@ProcessingStatus", SqlDbType.Int).Value = (int)OutboxStatus.Processing;
            updateCommand.Parameters.Add("@Ids", SqlDbType.NVarChar, -1).Value = string.Join(",", messageIds);
            await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await SqlServerCompat.CommitAsync(transaction, cancellationToken);
        return entries;
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public async Task<bool> MarkProcessedAsync(string entryId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"""
            UPDATE {_tableName}
            SET Status = @Status, ProcessedAt = @ProcessedAt
            WHERE Id = @Id
            """;

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)OutboxStatus.Processed;
        command.Parameters.Add("@ProcessedAt", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();
        command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;

        var result = await command.ExecuteNonQueryAsync(cancellationToken);
        return result > 0;
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public async Task<bool> MarkFailedAsync(string entryId, string error, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"""
            UPDATE {_tableName}
            SET Status = @Status, LastError = @Error, RetryCount = RetryCount + 1
            WHERE Id = @Id
            """;

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)OutboxStatus.Failed;
        command.Parameters.Add("@Error", SqlDbType.NVarChar, -1).Value = error;
        command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;

        var result = await command.ExecuteNonQueryAsync(cancellationToken);
        return result > 0;
    }
    /// <summary>
    /// Executes update retry count async.
    /// </summary>

    public async Task<bool> UpdateRetryCountAsync(string entryId, int retryCount, DateTimeOffset? nextRetry = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"""
            UPDATE {_tableName}
            SET Status = @Status, RetryCount = @RetryCount, NextRetryAt = @NextRetry
            WHERE Id = @Id
            """;

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)OutboxStatus.Pending;
        command.Parameters.Add("@RetryCount", SqlDbType.Int).Value = retryCount;
        command.Parameters.Add("@NextRetry", SqlDbType.DateTimeOffset).Value = (object?)nextRetry ?? DBNull.Value;
        command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = entryId;

        var result = await command.ExecuteNonQueryAsync(cancellationToken);
        return result > 0;
    }
    /// <summary>
    /// Executes get pending count async.
    /// </summary>

    public async Task<long> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"SELECT COUNT(*) FROM {_tableName} WHERE Status = @Status";

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)OutboxStatus.Pending;

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result ?? 0);
    }
    /// <summary>
    /// Executes get failed async.
    /// </summary>

    public async Task<IEnumerable<OutboxEntry>> GetFailedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var connection = new SqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"""
            SELECT TOP(@Limit)
                Id, MessagePayload, MessageType, Status, RetryCount, CreatedAt, ProcessedAt, NextRetryAt, LastError
            FROM {_tableName}
            WHERE Status = @Status
            ORDER BY CreatedAt DESC
            """;

        var entries = new List<OutboxEntry>();

        using var command = new SqlCommand(sql, connection);
        command.CommandTimeout = _options.CommandTimeout;
        command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
        command.Parameters.Add("@Status", SqlDbType.Int).Value = (int)OutboxStatus.Failed;

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var messagePayload = reader.GetString(1);
            var messageType = reader.GetString(2);

            var type = _typeResolver.Resolve(messageType);
            IMessage? message = null;
            if (type != null)
            {
                message = _jsonSerializer.DeserializeFromString(messagePayload, type, _jsonOptions) as IMessage;
            }

            if (message != null)
            {
                entries.Add(new OutboxEntry
                {
                    Id = reader.GetString(0),
                    Message = message,
                    Options = new OutboxOptions(),
                    Status = (OutboxStatus)reader.GetInt32(3),
                    RetryCount = reader.GetInt32(4),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(5),
                    ProcessedAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    NextRetryAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                    LastError = reader.IsDBNull(8) ? null : reader.GetString(8)
                });
            }
        }

        return entries;
    }

    private OutboxEntry MapToEntry(SqlDataReader reader)
    {
        var messagePayload = reader.GetString(reader.GetOrdinal("MessagePayload"));
        var messageType = reader.GetString(reader.GetOrdinal("MessageType"));

        var type = _typeResolver.Resolve(messageType);
        IMessage? message = null;
        if (type != null)
        {
            message = _jsonSerializer.DeserializeFromString(messagePayload, type, _jsonOptions) as IMessage;
        }

        return new OutboxEntry
        {
            Id = reader.GetString(reader.GetOrdinal("Id")),
            Message = message!,
            Options = new OutboxOptions(),
            Status = (OutboxStatus)reader.GetInt32(reader.GetOrdinal("Status")),
            RetryCount = reader.GetInt32(reader.GetOrdinal("RetryCount")),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("CreatedAt")),
            ProcessedAt = reader.IsDBNull(reader.GetOrdinal("ProcessedAt")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("ProcessedAt")),
            NextRetryAt = reader.IsDBNull(reader.GetOrdinal("NextRetryAt")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("NextRetryAt")),
            LastError = reader.IsDBNull(reader.GetOrdinal("LastError")) ? null : reader.GetString(reader.GetOrdinal("LastError"))
        };
    }
}
