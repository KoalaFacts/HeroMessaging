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
/// PostgreSQL implementation of inbox storage using pure ADO.NET
/// Provides message deduplication and idempotent message processing
/// </summary>
public class PostgreSqlInboxStorage : IInboxStorage, IInboxClaimStorage
{
    private readonly PostgreSqlStorageOptions _options;
    private readonly IDbConnectionProvider<NpgsqlConnection, NpgsqlTransaction> _connectionProvider;
    private readonly IDbSchemaInitializer _schemaInitializer;
    private readonly IJsonOptionsProvider _jsonOptionsProvider;
    private readonly string _tableName;
    private readonly TimeProvider _timeProvider;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlInboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public PostgreSqlInboxStorage(
        PostgreSqlStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IDbConnectionProvider<NpgsqlConnection, NpgsqlTransaction>? connectionProvider = null,
        IDbSchemaInitializer? schemaInitializer = null,
        IJsonOptionsProvider? jsonOptionsProvider = null)
        : this(options, timeProvider, jsonSerializer, connectionProvider, schemaInitializer, jsonOptionsProvider, typeResolver: null)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    internal PostgreSqlInboxStorage(
        PostgreSqlStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IDbConnectionProvider<NpgsqlConnection, NpgsqlTransaction>? connectionProvider,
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
        _connectionProvider = connectionProvider ?? new PostgreSqlConnectionProvider(options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null"));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _schemaInitializer = schemaInitializer ?? new PostgreSqlSchemaInitializer(_connectionProvider);
    }

    internal static PostgreSqlInboxStorage CreateAot(
        PostgreSqlStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver) =>
        new(options, timeProvider, jsonSerializer, typeResolver, connectionProvider: null, schemaInitializer: null, jsonOptionsProvider: null);

    private PostgreSqlInboxStorage(
        PostgreSqlStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver,
        IDbConnectionProvider<NpgsqlConnection, NpgsqlTransaction>? connectionProvider,
        IDbSchemaInitializer? schemaInitializer,
        IJsonOptionsProvider? jsonOptionsProvider)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _tableName = _options.GetFullTableName(_options.InboxTableName);
        _connectionProvider = connectionProvider ?? new PostgreSqlConnectionProvider(options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null"));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _schemaInitializer = schemaInitializer ?? new PostgreSqlSchemaInitializer(_connectionProvider);
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlInboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public PostgreSqlInboxStorage(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IJsonOptionsProvider? jsonOptionsProvider = null)
    {
        _connectionProvider = new PostgreSqlConnectionProvider(connection, transaction);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = DefaultMessageTypeResolver.Instance;
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();

        // Use default options when using shared connection
        _options = new PostgreSqlStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.InboxTableName);
        _schemaInitializer = new PostgreSqlSchemaInitializer(_connectionProvider);
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="PostgreSqlInboxStorage"/> with an explicit message type resolver.
    /// </summary>
    public PostgreSqlInboxStorage(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver,
        IJsonOptionsProvider? jsonOptionsProvider = null)
    {
        _connectionProvider = new PostgreSqlConnectionProvider(connection, transaction);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _options = new PostgreSqlStorageOptions { ConnectionString = connection.ConnectionString };
        _tableName = _options.GetFullTableName(_options.InboxTableName);
        _schemaInitializer = new PostgreSqlSchemaInitializer(_connectionProvider);
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryClaimAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = new NpgsqlConnection(_options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var resource = $"HeroMessaging.Inbox:{_tableName}:{messageId}";
            using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@resource, 0))", connection);
            command.Parameters.AddWithValue("resource", resource);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return new PostgreSqlInboxClaim(connection, resource);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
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
        // A no-op CREATE INDEX IF NOT EXISTS still takes a ShareLock on the table. On a unit-of-work connection it is
        // held until the business transaction ends and blocks every other transaction's Inbox admission; on a new
        // connection it waits for any open transaction that has admitted an entry. Skip the DDL when the table is complete.
        if (await IsSchemaCompleteAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // Create schema if needed
        if (!string.IsNullOrEmpty(_options.Schema))
        {
            await _schemaInitializer.InitializeSchemaAsync(_options.Schema, cancellationToken).ConfigureAwait(false);
        }

        // Create table
        var createTableSql = $"""
            CREATE TABLE IF NOT EXISTS {_tableName} (
                id VARCHAR(100) PRIMARY KEY,
                message_type TEXT NOT NULL,
                payload JSONB NOT NULL,
                source VARCHAR(200),
                status VARCHAR(50) NOT NULL DEFAULT 'Pending',
                received_at TIMESTAMPTZ NOT NULL,
                processed_at TIMESTAMPTZ,
                error TEXT,
                require_idempotency BOOLEAN NOT NULL DEFAULT true,
                deduplication_window_minutes INTEGER
            );

            CREATE INDEX IF NOT EXISTS idx_{_options.InboxTableName}_status ON {_tableName}(status);
            CREATE INDEX IF NOT EXISTS idx_{_options.InboxTableName}_received_at ON {_tableName}(received_at DESC);
            CREATE INDEX IF NOT EXISTS idx_{_options.InboxTableName}_processed_at ON {_tableName}(processed_at);
            """;

        await _schemaInitializer.ExecuteSchemaScriptAsync(createTableSql, cancellationToken).ConfigureAwait(false);
    }
    private async Task<bool> IsSchemaCompleteAsync(CancellationToken cancellationToken)
    {
        string[] indexes = [.. new[] { "status", "received_at", "processed_at" }
            .Select(suffix => PostgreSqlSchemaCatalog.ToStoredIdentifier($"idx_{_options.InboxTableName}_{suffix}"))
            .Distinct(StringComparer.Ordinal)];

        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PostgreSqlSchemaCatalog.TableAndIndexesExistAsync(connection, _connectionProvider.GetTransaction(), _tableName, indexes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Executes add async.
    /// </summary>

    public async Task<InboxEntry?> AddAsync(IMessage message, InboxOptions options, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {
            var messageId = message.MessageId.ToString();
            var now = _timeProvider.GetUtcNow();

            // Idempotent admission must be atomic with the retained database
            // primary key; a windowed pre-check alone races another writer.
            var conflictClause = options.RequireIdempotency
                ? "ON CONFLICT (id) DO NOTHING"
                : string.Empty;

            var sql = $"""
                INSERT INTO {_tableName} (id, message_type, payload, source, status, received_at, require_idempotency, deduplication_window_minutes)
                VALUES (@id, @message_type, @payload::jsonb, @source, @status, @received_at, @require_idempotency, @deduplication_window_minutes)
                {conflictClause}
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            var messageType = message.GetType();
            command.Parameters.AddWithValue("message_type", messageType.AssemblyQualifiedName ?? throw new InvalidOperationException("Message type cannot be resolved."));
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, messageType, _jsonOptionsProvider.GetOptions()));
            command.Parameters.AddWithValue("source", (object?)options.Source ?? DBNull.Value);
            command.Parameters.AddWithValue("status", "Pending");
            command.Parameters.AddWithValue("received_at", now);
            command.Parameters.AddWithValue("require_idempotency", options.RequireIdempotency);
            command.Parameters.AddWithValue("deduplication_window_minutes", (object?)options.DeduplicationWindow?.TotalMinutes ?? DBNull.Value);

            var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (inserted == 0 && options.RequireIdempotency)
                return null;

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
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
    /// <summary>
    /// Executes is duplicate async.
    /// </summary>

    public async Task<bool> IsDuplicateAsync(string messageId, TimeSpan? window = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {
            var sql = window.HasValue
                ? $"SELECT COUNT(1) FROM {_tableName} WHERE id = @id AND received_at >= @window_start"
                : $"SELECT COUNT(1) FROM {_tableName} WHERE id = @id";

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);

            if (window.HasValue)
            {
                var windowStart = _timeProvider.GetUtcNow().Subtract(window.Value);
                command.Parameters.AddWithValue("window_start", windowStart);
            }

            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            return count > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
    /// <summary>
    /// Executes get async.
    /// </summary>

    public async Task<InboxEntry?> GetAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                SELECT message_type, payload, source, status, received_at, processed_at, error, require_idempotency, deduplication_window_minutes
                FROM {_tableName}
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var messageType = reader.GetString(0);
                var payload = reader.GetString(1);
                var source = reader.IsDBNull(2) ? null : reader.GetString(2);
                var status = PostgreSqlCompat.ParseEnum<InboxStatus>(reader.GetString(3));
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
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public async Task<bool> MarkProcessedAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET status = @status, processed_at = @processed_at
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            command.Parameters.AddWithValue("status", "Processed");
            command.Parameters.AddWithValue("processed_at", _timeProvider.GetUtcNow());

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return rowsAffected > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes mark failed async.
    /// </summary>

    public async Task<bool> MarkFailedAsync(string messageId, string error, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET status = @status, processed_at = @processed_at, error = @error
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            command.Parameters.AddWithValue("status", "Failed");
            command.Parameters.AddWithValue("processed_at", _timeProvider.GetUtcNow());
            command.Parameters.AddWithValue("error", error);

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return rowsAffected > 0;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public async Task<IEnumerable<InboxEntry>> GetPendingAsync(InboxQuery query, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var whereClauses = new List<string>();
            var parameters = new List<NpgsqlParameter>();

            if (query.Status.HasValue)
            {
                whereClauses.Add("status = @status");
                parameters.Add(new NpgsqlParameter("status", query.Status.Value.ToString()));
            }

            if (query.OlderThan.HasValue)
            {
                whereClauses.Add("received_at < @older_than");
                parameters.Add(new NpgsqlParameter("older_than", query.OlderThan.Value.ToUniversalTime()));
            }

            if (query.NewerThan.HasValue)
            {
                whereClauses.Add("received_at > @newer_than");
                parameters.Add(new NpgsqlParameter("newer_than", query.NewerThan.Value.ToUniversalTime()));
            }

            var whereClause = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";

            var sql = $"""
                SELECT id, message_type, payload, source, status, received_at, processed_at, error, require_idempotency, deduplication_window_minutes
                FROM {_tableName}
                {whereClause}
                ORDER BY received_at ASC, id ASC
                LIMIT @limit
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("limit", query.Limit);
            foreach (var param in parameters)
            {
                command.Parameters.Add(param);
            }

            var entries = new List<InboxEntry>();
            List<(string Id, string Error)>? poisonRows = null;
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var messageId = reader.GetString(0);
                    var messageType = reader.GetString(1);
                    var payload = reader.GetString(2);
                    var source = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var status = PostgreSqlCompat.ParseEnum<InboxStatus>(reader.GetString(4));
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
                    SET status = 'Failed', processed_at = @processed_at, error = @error
                    WHERE id = @id AND status = 'Pending'
                    """;
                foreach (var (poisonId, poisonError) in poisonRows)
                {
                    using var failCommand = new NpgsqlCommand(failSql, connection, transaction);
                    failCommand.Parameters.AddWithValue("id", poisonId);
                    failCommand.Parameters.AddWithValue("processed_at", failedAt);
                    failCommand.Parameters.AddWithValue("error", poisonError);
                    await failCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            return entries;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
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

        return await GetPendingAsync(query, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// Executes get unprocessed count async.
    /// </summary>

    public async Task<long> GetUnprocessedCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"SELECT COUNT(1) FROM {_tableName} WHERE status = 'Pending'";

            using var command = new NpgsqlCommand(sql, connection, transaction);
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            return count;
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes cleanup old entries async.
    /// </summary>

    public async Task CleanupOldEntriesAsync(TimeSpan olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var now = _timeProvider.GetUtcNow();
            var cutoffTime = now.Subtract(olderThan);

            // Retention never shortens an entry's own deduplication window: removing the
            // row earlier would let a redelivery inside that window be admitted again.
            var sql = $"""
                DELETE FROM {_tableName}
                WHERE received_at < @cutoff_time
                AND status IN ('Processed', 'Failed')
                AND (deduplication_window_minutes IS NULL
                     OR received_at < @now - make_interval(mins => deduplication_window_minutes))
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("cutoff_time", cutoffTime);
            command.Parameters.AddWithValue("now", now);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!_connectionProvider.IsSharedConnection)
                await connection.DisposeAsync().ConfigureAwait(false);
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
