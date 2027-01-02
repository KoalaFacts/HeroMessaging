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
/// SQL Server implementation of inbox storage using pure ADO.NET
/// Provides message deduplication and idempotent message processing
/// </summary>
public class SqlServerInboxStorage : IInboxStorage, IInboxClaimStorage
{
    private readonly SqlServerStorageOptions _options;
    private readonly IDbConnectionProvider<SqlConnection, SqlTransaction> _connectionProvider;
    private readonly IDbSchemaInitializer _schemaInitializer;
    private readonly IJsonOptionsProvider _jsonOptionsProvider;
    private readonly string _tableName;
    private readonly TimeProvider _timeProvider;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerInboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public SqlServerInboxStorage(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IDbConnectionProvider<SqlConnection, SqlTransaction>? connectionProvider = null,
        IDbSchemaInitializer? schemaInitializer = null,
        IJsonOptionsProvider? jsonOptionsProvider = null)
        : this(options, timeProvider, jsonSerializer, connectionProvider, schemaInitializer, jsonOptionsProvider, typeResolver: null)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    internal SqlServerInboxStorage(
        SqlServerStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IDbConnectionProvider<SqlConnection, SqlTransaction>? connectionProvider,
        IDbSchemaInitializer? schemaInitializer,
        IJsonOptionsProvider? jsonOptionsProvider,
        IMessageTypeResolver? typeResolver)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = options.MessageTypeResolver ?? typeResolver ?? DefaultMessageTypeResolver.Instance;
        _tableName = _options.GetFullTableName(_options.InboxTableName);

        // Use provided dependencies or create defaults
        _connectionProvider = connectionProvider ?? new SqlServerConnectionProvider(options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null"));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _schemaInitializer = schemaInitializer ?? new SqlServerSchemaInitializer(_connectionProvider);
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerInboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerInboxStorage(
        SqlConnection connection,
        SqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IJsonOptionsProvider? jsonOptionsProvider = null)
    {
        _connectionProvider = new SqlServerConnectionProvider(connection, transaction);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = DefaultMessageTypeResolver.Instance;
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();

        // Use default options when using shared connection
        _options = new SqlServerStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.InboxTableName);
        _schemaInitializer = new SqlServerSchemaInitializer(_connectionProvider);
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="SqlServerInboxStorage"/> with an explicit message type resolver.
    /// </summary>
    public SqlServerInboxStorage(
        SqlConnection connection,
        SqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver,
        IJsonOptionsProvider? jsonOptionsProvider = null)
    {
        _connectionProvider = new SqlServerConnectionProvider(connection, transaction);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _options = new SqlServerStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.InboxTableName);
        _schemaInitializer = new SqlServerSchemaInitializer(_connectionProvider);
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryClaimAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = new SqlConnection(_options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var resource = $"HeroMessaging.Inbox:{_tableName}:{messageId}";
            using var command = new SqlCommand("sp_getapplock", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
            command.Parameters.Add("@LockMode", SqlDbType.NVarChar, 32).Value = "Exclusive";
            command.Parameters.Add("@LockOwner", SqlDbType.NVarChar, 32).Value = "Session";
            command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 0;
            var result = command.Parameters.Add("@RETURN_VALUE", SqlDbType.Int);
            result.Direction = ParameterDirection.ReturnValue;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if ((int)result.Value < 0)
            {
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
                return null;
            }

            return new SqlServerInboxClaim(connection, resource);
        }
        catch
        {
            await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
            throw;
        }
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
        await _schemaInitializer.InitializeSchemaAsync(_options.Schema, CancellationToken.None);

        var createTableSql = $"""
            IF NOT EXISTS (SELECT * FROM sys.tables t
                          JOIN sys.schemas s ON t.schema_id = s.schema_id
                          WHERE s.name = '{_options.Schema}' AND t.name = '{_options.InboxTableName}')
            BEGIN
                CREATE TABLE {_tableName} (
                    Id NVARCHAR(100) PRIMARY KEY,
                    MessageType NVARCHAR(MAX) NOT NULL,
                    Payload NVARCHAR(MAX) NOT NULL,
                    Source NVARCHAR(200) NULL,
                    Status NVARCHAR(50) NOT NULL DEFAULT 'Pending',
                    ReceivedAt DATETIMEOFFSET NOT NULL,
                    ProcessedAt DATETIMEOFFSET NULL,
                    Error NVARCHAR(MAX) NULL,
                    RequireIdempotency BIT NOT NULL DEFAULT 1,
                    DeduplicationWindowMinutes INT NULL,
                    INDEX IX_{_options.InboxTableName}_Status (Status),
                    INDEX IX_{_options.InboxTableName}_ReceivedAt (ReceivedAt DESC),
                    INDEX IX_{_options.InboxTableName}_ProcessedAt (ProcessedAt)
                )
            END
            """;

        await _schemaInitializer.ExecuteSchemaScriptAsync(createTableSql, CancellationToken.None);
    }
    /// <summary>
    /// Executes add async.
    /// </summary>

    public async Task<InboxEntry?> AddAsync(IMessage message, InboxOptions options, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var messageId = message.MessageId.ToString();
            var now = _timeProvider.GetUtcNow();

            // Serialize admission against the retained primary key. A windowed
            // pre-check can race another writer or miss an older retained row.
            var sql = options.RequireIdempotency
                ? $"""
                    DECLARE @AdmittedIds TABLE (Id NVARCHAR(100) NOT NULL);
                    INSERT INTO {_tableName} (Id, MessageType, Payload, Source, Status, ReceivedAt, RequireIdempotency, DeduplicationWindowMinutes)
                    OUTPUT INSERTED.Id INTO @AdmittedIds (Id)
                    SELECT @Id, @MessageType, @Payload, @Source, @Status, @ReceivedAt, @RequireIdempotency, @DeduplicationWindowMinutes
                    WHERE NOT EXISTS (
                        SELECT 1 FROM {_tableName} WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id
                    );
                    SELECT Id FROM @AdmittedIds;
                    """
                : $"""
                    INSERT INTO {_tableName} (Id, MessageType, Payload, Source, Status, ReceivedAt, RequireIdempotency, DeduplicationWindowMinutes)
                    VALUES (@Id, @MessageType, @Payload, @Source, @Status, @ReceivedAt, @RequireIdempotency, @DeduplicationWindowMinutes)
                    """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = messageId;
            var messageType = message.GetType();
            command.Parameters.Add("@MessageType", SqlDbType.NVarChar, -1).Value = messageType.AssemblyQualifiedName ?? throw new InvalidOperationException("Message type cannot be resolved.");
            command.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = _jsonSerializer.SerializeToString(message, messageType, _jsonOptionsProvider.GetOptions());
            command.Parameters.Add("@Source", SqlDbType.NVarChar, 200).Value = (object?)options.Source ?? DBNull.Value;
            command.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = "Pending";
            command.Parameters.Add("@ReceivedAt", SqlDbType.DateTimeOffset).Value = now;
            command.Parameters.Add("@RequireIdempotency", SqlDbType.Bit).Value = options.RequireIdempotency;
            command.Parameters.Add("@DeduplicationWindowMinutes", SqlDbType.Int).Value = (object?)options.DeduplicationWindow?.TotalMinutes ?? DBNull.Value;

            if (options.RequireIdempotency)
            {
                // OUTPUT INTO plus a final SELECT reports actual admission under
                // SET NOCOUNT ON and with enabled INSERT triggers on the target table.
                var insertedId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (insertedId is null)
                    return null;
            }
            else
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return new InboxEntry
            {
                Id = messageId,
                Message = message,
                Options = options,
                Status = InboxStatus.Pending,
                ReceivedAt = now
            };
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes is duplicate async.
    /// </summary>

    public async Task<bool> IsDuplicateAsync(string messageId, TimeSpan? window = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = window.HasValue
                ? $"SELECT COUNT(1) FROM {_tableName} WHERE Id = @Id AND ReceivedAt >= @WindowStart"
                : $"SELECT COUNT(1) FROM {_tableName} WHERE Id = @Id";

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = messageId;

            if (window.HasValue)
            {
                var windowStart = _timeProvider.GetUtcNow().Subtract(window.Value);
                command.Parameters.Add("@WindowStart", SqlDbType.DateTimeOffset).Value = windowStart;
            }

            var count = (int)await command.ExecuteScalarAsync(cancellationToken);
            return count > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get async.
    /// </summary>

    public async Task<InboxEntry?> GetAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                SELECT MessageType, Payload, Source, Status, ReceivedAt, ProcessedAt, Error, RequireIdempotency, DeduplicationWindowMinutes
                FROM {_tableName}
                WHERE Id = @Id
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = messageId;

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var messageType = reader.GetString(0);
                var payload = reader.GetString(1);
                var source = reader.IsDBNull(2) ? null : reader.GetString(2);
                var status = SqlServerCompat.ParseEnum<InboxStatus>(reader.GetString(3));
                var receivedAt = reader.GetFieldValue<DateTimeOffset>(4);
                var processedAt = reader.IsDBNull(5) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(5);
                var error = reader.IsDBNull(6) ? null : reader.GetString(6);
                var requireIdempotency = reader.GetBoolean(7);
                var deduplicationWindowMinutes = reader.IsDBNull(8) ? (int?)null : reader.GetInt32(8);

                var message = DeserializeMessage(messageType, payload);

                return new InboxEntry
                {
                    Id = messageId,
                    Message = message,
                    Options = new InboxOptions
                    {
                        Source = source,
                        RequireIdempotency = requireIdempotency,
                        DeduplicationWindow = deduplicationWindowMinutes.HasValue
                            ? TimeSpan.FromMinutes(deduplicationWindowMinutes.Value)
                            : null
                    },
                    Status = status,
                    ReceivedAt = receivedAt,
                    ProcessedAt = processedAt,
                    Error = error
                };
            }

            return null;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public async Task<bool> MarkProcessedAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET Status = @Status, ProcessedAt = @ProcessedAt
                WHERE Id = @Id
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = messageId;
            command.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = "Processed";
            command.Parameters.Add("@ProcessedAt", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public async Task<bool> MarkFailedAsync(string messageId, string error, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET Status = @Status, ProcessedAt = @ProcessedAt, Error = @Error
                WHERE Id = @Id
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = messageId;
            command.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = "Failed";
            command.Parameters.Add("@ProcessedAt", SqlDbType.DateTimeOffset).Value = _timeProvider.GetUtcNow();
            command.Parameters.Add("@Error", SqlDbType.NVarChar, -1).Value = error;

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public async Task<IEnumerable<InboxEntry>> GetPendingAsync(InboxQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var whereClauses = new List<string>();
            var parameters = new List<SqlParameter>();

            if (query.Status.HasValue)
            {
                whereClauses.Add("Status = @Status");
                parameters.Add(new SqlParameter("@Status", SqlDbType.NVarChar, 50) { Value = query.Status.Value.ToString() });
            }

            if (query.OlderThan.HasValue)
            {
                whereClauses.Add("ReceivedAt < @OlderThan");
                parameters.Add(new SqlParameter("@OlderThan", SqlDbType.DateTimeOffset) { Value = query.OlderThan.Value });
            }

            if (query.NewerThan.HasValue)
            {
                whereClauses.Add("ReceivedAt > @NewerThan");
                parameters.Add(new SqlParameter("@NewerThan", SqlDbType.DateTimeOffset) { Value = query.NewerThan.Value });
            }

            var whereClause = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";

            var sql = $"""
                SELECT Id, MessageType, Payload, Source, Status, ReceivedAt, ProcessedAt, Error, RequireIdempotency, DeduplicationWindowMinutes
                FROM {_tableName}
                {whereClause}
                ORDER BY ReceivedAt ASC, Id ASC
                OFFSET 0 ROWS
                FETCH NEXT @Limit ROWS ONLY
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@Limit", SqlDbType.Int).Value = query.Limit;
            foreach (var param in parameters)
            {
                command.Parameters.Add(param);
            }

            var entries = new List<InboxEntry>();
            List<(string Id, string Error)>? poisonRows = null;
            using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var messageId = reader.GetString(0);
                    var messageType = reader.GetString(1);
                    var payload = reader.GetString(2);
                    var source = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var status = SqlServerCompat.ParseEnum<InboxStatus>(reader.GetString(4));
                    var receivedAt = reader.GetFieldValue<DateTimeOffset>(5);
                    var processedAt = reader.IsDBNull(6) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(6);
                    var error = reader.IsDBNull(7) ? null : reader.GetString(7);
                    var requireIdempotency = reader.GetBoolean(8);
                    var deduplicationWindowMinutes = reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9);

                    IMessage message;
                    try
                    {
                        message = DeserializeMessage(messageType, payload);
                    }
                    catch (Exception ex)
                    {
                        // Isolate poison rows so one corrupt or unresolvable message cannot block healthy rows.
                        if (status == InboxStatus.Pending)
                        {
                            (poisonRows ??= []).Add((messageId, ex.Message));
                        }
                        continue;
                    }

                    entries.Add(new InboxEntry
                    {
                        Id = messageId,
                        Message = message,
                        Options = new InboxOptions
                        {
                            Source = source,
                            RequireIdempotency = requireIdempotency,
                            DeduplicationWindow = deduplicationWindowMinutes.HasValue
                                ? TimeSpan.FromMinutes(deduplicationWindowMinutes.Value)
                                : null
                        },
                        Status = status,
                        ReceivedAt = receivedAt,
                        ProcessedAt = processedAt,
                        Error = error
                    });
                }
            }

            if (poisonRows is not null)
            {
                var failedAt = _timeProvider.GetUtcNow();
                var failSql = $"""
                    UPDATE {_tableName}
                    SET Status = 'Failed', ProcessedAt = @ProcessedAt, Error = @Error
                    WHERE Id = @Id AND Status = 'Pending'
                    """;
                foreach (var (poisonId, poisonError) in poisonRows)
                {
                    using var failCommand = new SqlCommand(failSql, connection, transaction);
                    failCommand.Parameters.Add("@Id", SqlDbType.NVarChar, 100).Value = poisonId;
                    failCommand.Parameters.Add("@ProcessedAt", SqlDbType.DateTimeOffset).Value = failedAt;
                    failCommand.Parameters.Add("@Error", SqlDbType.NVarChar, -1).Value = poisonError;
                    await failCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            return entries;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get unprocessed async.
    /// </summary>

    public async Task<IEnumerable<InboxEntry>> GetUnprocessedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        var query = new InboxQuery
        {
            Status = InboxStatus.Pending,
            Limit = limit
        };

        return await GetPendingAsync(query, cancellationToken);
    }
    /// <summary>
    /// Executes get unprocessed count async.
    /// </summary>

    public async Task<long> GetUnprocessedCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"SELECT COUNT(1) FROM {_tableName} WHERE Status = 'Pending'";

            using var command = new SqlCommand(sql, connection, transaction);
            var count = (int)await command.ExecuteScalarAsync(cancellationToken);
            return count;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes cleanup old entries async.
    /// </summary>

    public async Task CleanupOldEntriesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();
            var cutoffTime = now.Subtract(olderThan);

            // Retention never shortens an entry's own deduplication window: removing the
            // row earlier would let a redelivery inside that window be admitted again.
            var sql = $"""
                DELETE FROM {_tableName}
                WHERE ReceivedAt < @CutoffTime
                AND Status IN ('Processed', 'Failed')
                AND (DeduplicationWindowMinutes IS NULL
                     OR DATEADD(MINUTE, DeduplicationWindowMinutes, ReceivedAt) < @Now)
                """;

            using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@CutoffTime", SqlDbType.DateTimeOffset).Value = cutoffTime;
            command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await SqlServerCompat.DisposeAsync(connection).ConfigureAwait(false);
        }
    }

    private IMessage DeserializeMessage(string messageTypeName, string payload)
    {
        var messageType = _typeResolver.Resolve(messageTypeName)
            ?? throw new InvalidOperationException($"Unable to resolve inbox message type: {messageTypeName}");
        return _jsonSerializer.DeserializeFromString(payload, messageType, _jsonOptionsProvider.GetOptions()) as IMessage
            ?? throw new InvalidOperationException($"Unable to deserialize inbox message type: {messageTypeName}");
    }
}
