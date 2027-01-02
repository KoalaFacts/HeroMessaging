#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Text.Json;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Npgsql;
using NpgsqlTypes;

namespace HeroMessaging.Storage.PostgreSql;

/// <summary>
/// PostgreSQL implementation of outbox storage using pure ADO.NET
/// Provides transactional outbox pattern for reliable message delivery
/// </summary>
public class PostgreSqlOutboxStorage : IExternalOutboxStorage
{
    /// <inheritdoc />
    public bool SupportsExternalClaims => !_connectionProvider.IsSharedConnection;

    private readonly PostgreSqlStorageOptions _options;
    private readonly IDbConnectionProvider<NpgsqlConnection, NpgsqlTransaction> _connectionProvider;
    private readonly IDbSchemaInitializer _schemaInitializer;
    private readonly IJsonOptionsProvider _jsonOptionsProvider;
    private const string TopicDestinationType = "topic";
    private readonly string _tableName;
    private readonly TimeProvider _timeProvider;
    private readonly IJsonSerializer _jsonSerializer;
    private readonly IMessageTypeResolver _typeResolver;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlOutboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public PostgreSqlOutboxStorage(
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
    internal PostgreSqlOutboxStorage(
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
        _tableName = _options.GetFullTableName(_options.OutboxTableName);

        // Use provided dependencies or create defaults
        _connectionProvider = connectionProvider ?? new PostgreSqlConnectionProvider(options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null"));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _schemaInitializer = schemaInitializer ?? new PostgreSqlSchemaInitializer(_connectionProvider);
    }

    internal static PostgreSqlOutboxStorage CreateAot(
        PostgreSqlStorageOptions options,
        TimeProvider timeProvider,
        IJsonSerializer jsonSerializer,
        IMessageTypeResolver typeResolver) =>
        new(options, timeProvider, jsonSerializer, typeResolver, connectionProvider: null, schemaInitializer: null, jsonOptionsProvider: null);

    private PostgreSqlOutboxStorage(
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
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _connectionProvider = connectionProvider ?? new PostgreSqlConnectionProvider(options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null"));
        _jsonOptionsProvider = jsonOptionsProvider ?? new DefaultJsonOptionsProvider();
        _schemaInitializer = schemaInitializer ?? new PostgreSqlSchemaInitializer(_connectionProvider);
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlOutboxStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public PostgreSqlOutboxStorage(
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
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _schemaInitializer = new PostgreSqlSchemaInitializer(_connectionProvider);
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="PostgreSqlOutboxStorage"/> with an explicit message type resolver.
    /// </summary>
    public PostgreSqlOutboxStorage(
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
        _tableName = _options.GetFullTableName(_options.OutboxTableName);
        _schemaInitializer = new PostgreSqlSchemaInitializer(_connectionProvider);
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
        // ALTER TABLE and CREATE INDEX lock the table even when "IF NOT EXISTS" makes them no-ops. On a
        // unit-of-work connection that lock is held until the business transaction ends, which serialises
        // every business transaction and blocks Outbox workers. Read the catalog first and skip the DDL
        // when the table is already complete.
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
                message_type VARCHAR(500) NOT NULL,
                payload JSONB NOT NULL,
                destination VARCHAR(200),
                status VARCHAR(50) NOT NULL DEFAULT 'Pending',
                retry_count INTEGER NOT NULL DEFAULT 0,
                max_retries INTEGER NOT NULL DEFAULT 3,
                retry_delay_ms BIGINT,
                destination_type VARCHAR(16),
                routing_key VARCHAR(255),
                created_at TIMESTAMPTZ NOT NULL,
                processed_at TIMESTAMPTZ,
                next_retry_at TIMESTAMPTZ,
                lease_token UUID,
                lease_expires_at TIMESTAMPTZ,
                last_error TEXT
            );

            ALTER TABLE {_tableName} ADD COLUMN IF NOT EXISTS retry_delay_ms BIGINT;
            ALTER TABLE {_tableName} ADD COLUMN IF NOT EXISTS destination_type VARCHAR(16);
            ALTER TABLE {_tableName} ADD COLUMN IF NOT EXISTS routing_key VARCHAR(255);
            ALTER TABLE {_tableName} ADD COLUMN IF NOT EXISTS lease_token UUID;
            ALTER TABLE {_tableName} ADD COLUMN IF NOT EXISTS lease_expires_at TIMESTAMPTZ;

            CREATE INDEX IF NOT EXISTS idx_{_options.OutboxTableName}_status ON {_tableName}(status);
            CREATE INDEX IF NOT EXISTS idx_{_options.OutboxTableName}_next_retry ON {_tableName}(next_retry_at) WHERE status = 'Pending';
            CREATE INDEX IF NOT EXISTS idx_{_options.OutboxTableName}_created_at ON {_tableName}(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_{_options.OutboxTableName}_lease ON {_tableName}(lease_expires_at) WHERE status = 'Processing' AND destination IS NOT NULL;
            """;

        await _schemaInitializer.ExecuteSchemaScriptAsync(createTableSql, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsSchemaCompleteAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                (SELECT COUNT(*) FROM pg_catalog.pg_attribute a
                 WHERE a.attrelid = to_regclass(@table)
                   AND a.attname IN ('retry_delay_ms', 'lease_token', 'lease_expires_at', 'destination_type', 'routing_key')
                   AND NOT a.attisdropped)
              + (SELECT COUNT(*) FROM pg_catalog.pg_index i
                 JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
                 WHERE i.indrelid = to_regclass(@table) AND c.relname = ANY(@indexes))
            """;

        var table = _options.OutboxTableName;
        var indexes = new[] { "status", "next_retry", "created_at", "lease" }
            .Select(suffix => PostgreSqlSchemaCatalog.ToStoredIdentifier($"idx_{table}_{suffix}"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var command = new NpgsqlCommand(sql, connection, _connectionProvider.GetTransaction());
            command.Parameters.AddWithValue("table", _tableName);
            command.Parameters.AddWithValue("indexes", indexes);
            var found = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
            return found == 5 + indexes.Length;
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

    public async Task<OutboxEntry> AddAsync(IMessage message, OutboxOptions options, CancellationToken cancellationToken = default)
    {
        OutboxAddressValidator.Validate(options);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var entryId = Guid.NewGuid().ToString();
            var now = _timeProvider.GetUtcNow();

            var sql = $"""
                INSERT INTO {_tableName} (id, message_type, payload, destination, destination_type, routing_key, status, retry_count, max_retries, retry_delay_ms, created_at)
                VALUES (@id, @message_type, @payload::jsonb, @destination, @destination_type, @routing_key, @status, @retry_count, @max_retries, @retry_delay_ms, @created_at)
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", entryId);
            var messageType = message.GetType();
            command.Parameters.AddWithValue("message_type", messageType.AssemblyQualifiedName ?? throw new InvalidOperationException("Message type cannot be resolved."));
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, messageType, _jsonOptionsProvider.GetOptions()));
            command.Parameters.AddWithValue("destination", (object?)options.Destination ?? options.Topic ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("destination_type", options.Topic is null ? DBNull.Value : TopicDestinationType);
            command.Parameters.AddWithValue("routing_key", (object?)options.RoutingKey ?? DBNull.Value);
            command.Parameters.AddWithValue("status", "Pending");
            command.Parameters.AddWithValue("retry_count", 0);
            command.Parameters.AddWithValue("max_retries", options.MaxRetries);
            command.Parameters.Add(new NpgsqlParameter("retry_delay_ms", NpgsqlDbType.Bigint)
            {
                Value = options.RetryDelay is null ? DBNull.Value : (long)options.RetryDelay.Value.TotalMilliseconds
            });
            command.Parameters.AddWithValue("created_at", now);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return new OutboxEntry
            {
                Id = entryId,
                Message = message,
                Options = options,
                Status = OutboxStatus.Pending,
                RetryCount = 0,
                CreatedAt = now
            };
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

    public Task<IEnumerable<OutboxEntry>> GetPendingAsync(OutboxQuery query, CancellationToken cancellationToken = default)
        => QueryAsync(query, localOnly: false, cancellationToken);

    /// <inheritdoc />
    public Task<IEnumerable<OutboxEntry>> GetLocalPendingAsync(int limit, CancellationToken cancellationToken = default)
        => QueryAsync(new OutboxQuery { Status = OutboxStatus.Pending, Limit = limit }, localOnly: true, cancellationToken);

    private async Task<IEnumerable<OutboxEntry>> QueryAsync(OutboxQuery query, bool localOnly, CancellationToken cancellationToken)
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
                whereClauses.Add("created_at < @older_than");
                parameters.Add(new NpgsqlParameter("older_than", query.OlderThan.Value.ToUniversalTime()));
            }

            if (query.NewerThan.HasValue)
            {
                whereClauses.Add("created_at > @newer_than");
                parameters.Add(new NpgsqlParameter("newer_than", query.NewerThan.Value.ToUniversalTime()));
            }

            if (localOnly)
            {
                whereClauses.Add("destination IS NULL");
                whereClauses.Add("(next_retry_at IS NULL OR next_retry_at <= @now)");
                parameters.Add(new NpgsqlParameter("now", _timeProvider.GetUtcNow()));
            }

            var whereClause = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";

            var sql = $"""
                SELECT id, message_type, payload, destination, status, retry_count, max_retries, created_at, processed_at, next_retry_at, last_error, retry_delay_ms, destination_type, routing_key
                FROM {_tableName}
                {whereClause}
                ORDER BY created_at ASC
                LIMIT @limit
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("limit", query.Limit);
            foreach (var param in parameters)
            {
                command.Parameters.Add(param);
            }

            var entries = new List<OutboxEntry>();
            List<(string Id, string Error)>? poisonRows = null;
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var id = reader.GetString(0);
                    try
                    {
                        entries.Add(ReadEntry(reader));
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
                    SET status = 'Failed', last_error = @error
                    WHERE id = @id AND status = 'Pending'
                    """;
                foreach (var (poisonId, poisonError) in poisonRows)
                {
                    using var failCommand = new NpgsqlCommand(failSql, connection, transaction);
                    failCommand.Parameters.AddWithValue("id", poisonId);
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

    private OutboxEntry ReadEntry(NpgsqlDataReader reader)
    {
        var messageTypeName = reader.GetString(1);
        var messageType = _typeResolver.Resolve(messageTypeName)
            ?? throw new InvalidOperationException($"Unable to resolve outbox message type: {messageTypeName}");
        var message = _jsonSerializer.DeserializeFromString(reader.GetString(2), messageType, _jsonOptionsProvider.GetOptions()) as IMessage
            ?? throw new InvalidOperationException($"Unable to deserialize outbox message type: {messageTypeName}");
        var isTopic = !reader.IsDBNull(12) && reader.GetString(12) == TopicDestinationType;

        return new OutboxEntry
        {
            Id = reader.GetString(0),
            Message = message,
            Options = new OutboxOptions
            {
                Destination = isTopic || reader.IsDBNull(3) ? null : reader.GetString(3),
                Topic = isTopic ? reader.GetString(3) : null,
                RoutingKey = reader.IsDBNull(13) ? null : reader.GetString(13),
                MaxRetries = reader.GetInt32(6),
                RetryDelay = reader.IsDBNull(11) ? null : TimeSpan.FromMilliseconds(reader.GetInt64(11))
            },
            Status = PostgreSqlCompat.ParseEnum<OutboxStatus>(reader.GetString(4)),
            RetryCount = reader.GetInt32(5),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(7),
            ProcessedAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            NextRetryAt = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            LastError = reader.IsDBNull(10) ? null : reader.GetString(10)
        };
    }
    /// <summary>
    /// Executes get pending async.
    /// </summary>

    public async Task<IEnumerable<OutboxEntry>> GetPendingAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        var query = new OutboxQuery
        {
            Status = OutboxStatus.Pending,
            Limit = limit
        };

        return await GetPendingAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxLease>> ClaimExternalAsync(int limit, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        PostgreSqlCompat.ThrowIfNegativeOrZero(limit, nameof(limit));
        if (leaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_connectionProvider.IsSharedConnection)
            throw new InvalidOperationException("External outbox claims require a standalone connection.");

        await using var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var token = Guid.NewGuid();
        var sql = $"""
            WITH candidates AS (
                SELECT id FROM {_tableName}
                WHERE destination IS NOT NULL
                  AND ((status = 'Pending' AND (next_retry_at IS NULL OR next_retry_at <= CURRENT_TIMESTAMP))
                       OR (status = 'Processing' AND lease_expires_at <= CURRENT_TIMESTAMP))
                ORDER BY created_at ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_tableName} AS entry
            SET status = 'Processing', lease_token = @token, lease_expires_at = CURRENT_TIMESTAMP + @lease_duration,
                next_retry_at = NULL
            FROM candidates
            WHERE entry.id = candidates.id
            RETURNING entry.id, entry.message_type, entry.payload, entry.destination, entry.status,
                      entry.retry_count, entry.max_retries, entry.created_at, entry.processed_at,
                      entry.next_retry_at, entry.last_error, entry.retry_delay_ms,
                      entry.destination_type, entry.routing_key
            """;

        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.Add(new NpgsqlParameter("lease_duration", NpgsqlDbType.Interval) { Value = leaseDuration });

        var claims = new List<OutboxLease>();
        List<(string Id, string Error)>? poisonRows = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                try
                {
                    claims.Add(new OutboxLease(ReadEntry(reader), token));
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
                SET status = 'Failed', last_error = @error, lease_token = NULL, lease_expires_at = NULL
                WHERE id = @id AND lease_token = @token
                """;
            foreach (var (poisonId, poisonError) in poisonRows)
            {
                using var failCommand = new NpgsqlCommand(failSql, connection);
                failCommand.Parameters.AddWithValue("id", poisonId);
                failCommand.Parameters.AddWithValue("token", token);
                failCommand.Parameters.AddWithValue("error", poisonError);
                await failCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return claims;
    }

    /// <inheritdoc />
    public async Task<bool> RenewExternalAsync(string entryId, Guid token, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        if (leaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_connectionProvider.IsSharedConnection)
            throw new InvalidOperationException("External outbox leases require a standalone connection.");

        await using var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var sql = $"""
            UPDATE {_tableName}
            SET lease_expires_at = CURRENT_TIMESTAMP + @lease_duration
            WHERE id = @id AND lease_token = @token AND lease_expires_at > CURRENT_TIMESTAMP
              AND status = 'Processing' AND destination IS NOT NULL
            """;
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", entryId);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.Add(new NpgsqlParameter("lease_duration", NpgsqlDbType.Interval) { Value = leaseDuration });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public Task<bool> CompleteExternalAsync(string entryId, Guid token, CancellationToken cancellationToken = default)
        => UpdateExternalAsync(entryId, token, OutboxStatus.Processed, null, null, null, cancellationToken);

    /// <inheritdoc />
    public Task<bool> RetryExternalAsync(string entryId, Guid token, int retryCount, DateTimeOffset nextRetry, string error, CancellationToken cancellationToken = default)
        => UpdateExternalAsync(entryId, token, OutboxStatus.Pending, retryCount, nextRetry, error, cancellationToken);

    /// <inheritdoc />
    public Task<bool> FailExternalAsync(string entryId, Guid token, int retryCount, string error, CancellationToken cancellationToken = default)
        => UpdateExternalAsync(entryId, token, OutboxStatus.Failed, retryCount, null, error, cancellationToken);

    private async Task<bool> UpdateExternalAsync(
        string entryId, Guid token, OutboxStatus status, int? retryCount,
        DateTimeOffset? nextRetry, string? error, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (_connectionProvider.IsSharedConnection)
            throw new InvalidOperationException("External outbox leases require a standalone connection.");

        await using var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var sql = $"""
            UPDATE {_tableName}
            SET status = @status, retry_count = COALESCE(@retry_count, retry_count),
                next_retry_at = @next_retry_at, last_error = @last_error,
                processed_at = CASE WHEN @final THEN CURRENT_TIMESTAMP ELSE NULL END,
                lease_token = NULL, lease_expires_at = NULL
            WHERE id = @id AND lease_token = @token AND lease_expires_at > CURRENT_TIMESTAMP
              AND status = 'Processing' AND destination IS NOT NULL
            """;
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", entryId);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("status", status.ToString());
        command.Parameters.Add(new NpgsqlParameter("retry_count", NpgsqlDbType.Integer) { Value = retryCount is null ? DBNull.Value : retryCount.Value });
        command.Parameters.Add(new NpgsqlParameter("next_retry_at", NpgsqlDbType.TimestampTz) { Value = nextRetry is null ? DBNull.Value : nextRetry.Value.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter("last_error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        command.Parameters.AddWithValue("final", status is OutboxStatus.Processed or OutboxStatus.Failed);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
    /// <summary>
    /// Executes mark processed async.
    /// </summary>

    public async Task<bool> MarkProcessedAsync(string entryId, CancellationToken cancellationToken = default)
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
            command.Parameters.AddWithValue("id", entryId);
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

    public async Task<bool> MarkFailedAsync(string entryId, string error, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET status = @status, processed_at = @processed_at, last_error = @last_error
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", entryId);
            command.Parameters.AddWithValue("status", "Failed");
            command.Parameters.AddWithValue("processed_at", _timeProvider.GetUtcNow());
            command.Parameters.AddWithValue("last_error", error);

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
    /// Executes update retry count async.
    /// </summary>

    public async Task<bool> UpdateRetryCountAsync(string entryId, int retryCount, DateTimeOffset? nextRetry = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connection = await _connectionProvider.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = _connectionProvider.GetTransaction();

        try
        {

            var sql = $"""
                UPDATE {_tableName}
                SET retry_count = @retry_count, next_retry_at = @next_retry_at
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", entryId);
            command.Parameters.AddWithValue("retry_count", retryCount);
            command.Parameters.AddWithValue("next_retry_at", (object?)nextRetry?.ToUniversalTime() ?? DBNull.Value);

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
    /// Executes get pending count async.
    /// </summary>

    public async Task<long> GetPendingCountAsync(CancellationToken cancellationToken = default)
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
    /// Executes get failed async.
    /// </summary>

    public async Task<IEnumerable<OutboxEntry>> GetFailedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        var query = new OutboxQuery
        {
            Status = OutboxStatus.Failed,
            Limit = limit
        };

        return await GetPendingAsync(query, cancellationToken).ConfigureAwait(false);
    }
}
