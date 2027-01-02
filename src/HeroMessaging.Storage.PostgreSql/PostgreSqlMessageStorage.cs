using System.Data;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Text.Json;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Npgsql;

namespace HeroMessaging.Storage.PostgreSql;

/// <summary>
/// PostgreSQL implementation of message storage using pure ADO.NET
/// </summary>
public class PostgreSqlMessageStorage : IMessageStorage
{
    // SECURITY: Whitelist mapping valid column names to canonical identifiers for ORDER BY to prevent SQL injection
    private static readonly Dictionary<string, string> AllowedOrderByColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["id"] = "id",
        ["message_type"] = "message_type",
        ["timestamp"] = "timestamp",
        ["correlation_id"] = "correlation_id",
        ["collection"] = "collection",
        ["expires_at"] = "expires_at",
        ["created_at"] = "created_at"
    };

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
    /// Validates that an ORDER BY column name is in the allowed whitelist.
    /// SECURITY: Prevents SQL injection via ORDER BY clause.
    /// </summary>
    private static string ValidateOrderByColumn(string? columnName)
    {
        if (columnName is null)
        {
            return "timestamp";
        }

        if (!AllowedOrderByColumns.TryGetValue(columnName, out var canonical))
        {
            throw new ArgumentException(
                $"Invalid ORDER BY column '{columnName}'. Allowed columns: {string.Join(", ", AllowedOrderByColumns.Values)}",
                nameof(columnName));
        }

        return canonical;
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlMessageStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    public PostgreSqlMessageStorage(PostgreSqlStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
        : this(options, timeProvider, jsonSerializer, typeResolver: null)
    {
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver (for example via options.MessageTypeResolver or AddGeneratedMessageTypeResolver()) for NativeAOT.")]
#endif
    internal PostgreSqlMessageStorage(PostgreSqlStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver? typeResolver)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionString = options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null");
        _tableName = _options.GetFullTableName(_options.MessagesTableName);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = options.MessageTypeResolver ?? typeResolver ?? DefaultMessageTypeResolver.Instance;

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    internal static PostgreSqlMessageStorage CreateAot(PostgreSqlStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver) =>
        new(options, timeProvider, jsonSerializer, typeResolver, aotMarker: true);

    private PostgreSqlMessageStorage(PostgreSqlStorageOptions options, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver, bool aotMarker)
    {
        _ = aotMarker;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _connectionString = options.ConnectionString ?? throw new ArgumentNullException(nameof(options), "ConnectionString cannot be null");
        _tableName = _options.GetFullTableName(_options.MessagesTableName);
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
    /// Initializes a new instance of the <see cref="PostgreSqlMessageStorage"/> class.
    /// </summary>

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Supply an explicit IMessageTypeResolver for NativeAOT.")]
#endif
    public PostgreSqlMessageStorage(NpgsqlConnection connection, NpgsqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;
        _connectionString = connection.ConnectionString ?? string.Empty;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = DefaultMessageTypeResolver.Instance;

        // Use default options when using shared connection
        _options = new PostgreSqlStorageOptions { ConnectionString = connection.ConnectionString! };
        _tableName = _options.GetFullTableName(_options.MessagesTableName);

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="PostgreSqlMessageStorage"/> with an explicit message type resolver.
    /// </summary>
    public PostgreSqlMessageStorage(NpgsqlConnection connection, NpgsqlTransaction? transaction, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver)
    {
        _sharedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _sharedTransaction = transaction;
        _connectionString = connection.ConnectionString ?? string.Empty;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        _typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
        _options = new PostgreSqlStorageOptions { ConnectionString = connection.ConnectionString! };
        _tableName = _options.GetFullTableName(_options.MessagesTableName);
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
        await connection.OpenAsync();
        return connection;
    }

    private NpgsqlTransaction? GetTransaction()
    {
        return _sharedTransaction;
    }

    /// <summary>
    /// Ensures the database schema is initialized. Uses lazy initialization to avoid blocking constructor.
    /// </summary>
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
            string[] indexes = [.. new[] { "timestamp", "type", "correlation_id", "collection", "expires_at" }
                .Select(suffix => $"idx_{_options.MessagesTableName}_{suffix}".ToLowerInvariant())];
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
                message_type VARCHAR(500) NOT NULL,
                payload JSONB NOT NULL,
                timestamp TIMESTAMPTZ NOT NULL,
                correlation_id VARCHAR(100),
                collection VARCHAR(100),
                metadata JSONB,
                expires_at TIMESTAMPTZ,
                created_at TIMESTAMPTZ NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_{_options.MessagesTableName}_timestamp ON {_tableName}(timestamp DESC);
            CREATE INDEX IF NOT EXISTS idx_{_options.MessagesTableName}_type ON {_tableName}(message_type);
            CREATE INDEX IF NOT EXISTS idx_{_options.MessagesTableName}_correlation_id ON {_tableName}(correlation_id);
            CREATE INDEX IF NOT EXISTS idx_{_options.MessagesTableName}_collection ON {_tableName}(collection);
            CREATE INDEX IF NOT EXISTS idx_{_options.MessagesTableName}_expires_at ON {_tableName}(expires_at) WHERE expires_at IS NOT NULL;
            """;

        using var command = new NpgsqlCommand(createTableSql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// Executes store async.
    /// </summary>

    public async Task<string> StoreAsync(IMessage message, MessageStorageOptions? options = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var messageId = Guid.NewGuid().ToString();
            var expiresAt = options?.Ttl != null
                ? _timeProvider.GetUtcNow().Add(options.Ttl.Value)
                : (DateTimeOffset?)null;

            var sql = $"""
                INSERT INTO {_tableName} (id, message_type, payload, timestamp, correlation_id, collection, metadata, expires_at, created_at)
                VALUES (@id, @message_type, @payload::jsonb, @timestamp, @correlation_id, @collection, @metadata::jsonb, @expires_at, @created_at)
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            command.Parameters.AddWithValue("message_type", message.GetType().FullName ?? "Unknown");
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, _jsonOptions));
            command.Parameters.AddWithValue("timestamp", message.Timestamp.ToUniversalTime());
            command.Parameters.AddWithValue("correlation_id", (object?)message.CorrelationId ?? DBNull.Value);
            command.Parameters.AddWithValue("collection", (object?)options?.Collection ?? DBNull.Value);
            command.Parameters.AddWithValue("metadata", options?.Metadata != null
                ? _jsonSerializer.SerializeToString(options.Metadata, _jsonOptions)
                : DBNull.Value);
            command.Parameters.AddWithValue("expires_at", (object?)expiresAt?.ToUniversalTime() ?? DBNull.Value);
            command.Parameters.AddWithValue("created_at", _timeProvider.GetUtcNow());

            await command.ExecuteNonQueryAsync(cancellationToken);
            return messageId;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes retrieve async.
    /// </summary>

    public async Task<T?> RetrieveAsync<T>(string messageId, CancellationToken cancellationToken = default) where T : IMessage
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var sql = $"""
                SELECT payload FROM {_tableName}
                WHERE id = @id
                AND (expires_at IS NULL OR expires_at > NOW())
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var payload = reader.GetString(0);
                return _jsonSerializer.DeserializeFromString<T>(payload, _jsonOptions);
            }

            return default;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes delete async.
    /// </summary>

    public async Task<bool> DeleteAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var sql = $"DELETE FROM {_tableName} WHERE id = @id";

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes exists async.
    /// </summary>

    public async Task<bool> ExistsAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var sql = $"""
                SELECT COUNT(1) FROM {_tableName}
                WHERE id = @id
                AND (expires_at IS NULL OR expires_at > NOW())
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);

            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
            return count > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes query async.
    /// </summary>

    public async Task<IEnumerable<T>> QueryAsync<T>(MessageQuery query, CancellationToken cancellationToken = default) where T : IMessage
    {
        if (query is null)
            throw new ArgumentNullException(nameof(query));

        var orderBy = ValidateOrderByColumn(query.OrderBy);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var whereClauses = new List<string> { "(expires_at IS NULL OR expires_at > NOW())" };
            var parameters = new List<NpgsqlParameter>();

            if (!string.IsNullOrEmpty(query.Collection))
            {
                whereClauses.Add("collection = @collection");
                parameters.Add(new NpgsqlParameter("collection", query.Collection));
            }

            if (query.FromTimestamp.HasValue)
            {
                whereClauses.Add("timestamp >= @from_timestamp");
                parameters.Add(new NpgsqlParameter("from_timestamp", query.FromTimestamp.Value.ToUniversalTime()));
            }

            if (query.ToTimestamp.HasValue)
            {
                whereClauses.Add("timestamp <= @to_timestamp");
                parameters.Add(new NpgsqlParameter("to_timestamp", query.ToTimestamp.Value.ToUniversalTime()));
            }

            var whereClause = string.Join(" AND ", whereClauses);
            var orderDirection = query.Ascending ? "ASC" : "DESC";
            var limit = query.Limit ?? 100;
            var offset = query.Offset ?? 0;

            var sql = $"""
                SELECT payload FROM {_tableName}
                WHERE {whereClause}
                ORDER BY {orderBy} {orderDirection}
                LIMIT @limit OFFSET @offset
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("limit", limit);
            command.Parameters.AddWithValue("offset", offset);

            foreach (var param in parameters)
            {
                command.Parameters.Add(param);
            }

            var messages = new List<T>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var payload = reader.GetString(0);
                var message = _jsonSerializer.DeserializeFromString<T>(payload, _jsonOptions);
                if (message != null)
                {
                    messages.Add(message);
                }
            }

            return messages;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes update async.
    /// </summary>

    public async Task<bool> UpdateAsync(string messageId, IMessage message, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var sql = $"""
                UPDATE {_tableName}
                SET payload = @payload::jsonb,
                    message_type = @message_type,
                    timestamp = @timestamp,
                    correlation_id = @correlation_id
                WHERE id = @id
                """;

            using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, _jsonOptions));
            command.Parameters.AddWithValue("message_type", message.GetType().FullName ?? "Unknown");
            command.Parameters.AddWithValue("timestamp", message.Timestamp.ToUniversalTime());
            command.Parameters.AddWithValue("correlation_id", (object?)message.CorrelationId ?? DBNull.Value);

            var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
            return rowsAffected > 0;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes count async.
    /// </summary>

    public async Task<long> CountAsync(MessageQuery? query = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var whereClauses = new List<string> { "(expires_at IS NULL OR expires_at > NOW())" };
            var parameters = new List<NpgsqlParameter>();

            if (query != null)
            {
                if (!string.IsNullOrEmpty(query.Collection))
                {
                    whereClauses.Add("collection = @collection");
                    parameters.Add(new NpgsqlParameter("collection", query.Collection));
                }

                if (query.FromTimestamp.HasValue)
                {
                    whereClauses.Add("timestamp >= @from_timestamp");
                    parameters.Add(new NpgsqlParameter("from_timestamp", query.FromTimestamp.Value.ToUniversalTime()));
                }

                if (query.ToTimestamp.HasValue)
                {
                    whereClauses.Add("timestamp <= @to_timestamp");
                    parameters.Add(new NpgsqlParameter("to_timestamp", query.ToTimestamp.Value.ToUniversalTime()));
                }
            }

            var whereClause = string.Join(" AND ", whereClauses);

            var sql = $"SELECT COUNT(1) FROM {_tableName} WHERE {whereClause}";

            using var command = new NpgsqlCommand(sql, connection, transaction);

            foreach (var param in parameters)
            {
                command.Parameters.Add(param);
            }

            var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
            return count;
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes clear async.
    /// </summary>

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = await GetConnectionAsync().ConfigureAwait(false);
        var transaction = GetTransaction();

        try
        {
            var sql = $"TRUNCATE TABLE {_tableName}";

            using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (_sharedConnection == null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
    /// <summary>
    /// Executes store async.
    /// </summary>

    // New interface methods for compatibility with test infrastructure
    public async Task StoreAsync(IMessage message, IStorageTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        NpgsqlConnection? connection = null;
        NpgsqlTransaction? npgsqlTransaction = null;

        if (transaction is PostgreSqlStorageTransaction postgresTransaction)
        {
            connection = postgresTransaction.Connection;
            npgsqlTransaction = postgresTransaction.Transaction;
        }

        if (connection == null)
        {
            connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            var messageId = message.MessageId.ToString();
            var sql = $"""
                INSERT INTO {_tableName} (id, message_type, payload, timestamp, correlation_id, created_at)
                VALUES (@id, @message_type, @payload::jsonb, @timestamp, @correlation_id, @created_at)
                """;

            using var command = new NpgsqlCommand(sql, connection, npgsqlTransaction);
            command.Parameters.AddWithValue("id", messageId);
            var messageType = message.GetType();
            command.Parameters.AddWithValue("message_type", messageType.AssemblyQualifiedName ?? "Unknown");
            command.Parameters.AddWithValue("payload", _jsonSerializer.SerializeToString(message, messageType, _jsonOptions));
            command.Parameters.AddWithValue("timestamp", message.Timestamp.ToUniversalTime());
            command.Parameters.AddWithValue("correlation_id", (object?)message.CorrelationId ?? DBNull.Value);
            command.Parameters.AddWithValue("created_at", _timeProvider.GetUtcNow());

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (transaction == null && connection != null)
            {
                await connection.DisposeAsync();
            }
        }
    }
    /// <summary>
    /// Executes retrieve async.
    /// </summary>

    public async Task<IMessage?> RetrieveAsync(Guid messageId, IStorageTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        NpgsqlConnection? connection = null;
        NpgsqlTransaction? npgsqlTransaction = null;

        if (transaction is PostgreSqlStorageTransaction postgresTransaction)
        {
            connection = postgresTransaction.Connection;
            npgsqlTransaction = postgresTransaction.Transaction;
        }

        if (connection == null)
        {
            connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            var sql = $"""
                SELECT payload, message_type FROM {_tableName}
                WHERE id = @id
                AND (expires_at IS NULL OR expires_at > NOW())
                """;

            using var command = new NpgsqlCommand(sql, connection, npgsqlTransaction);
            command.Parameters.AddWithValue("id", messageId.ToString());

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var payload = reader.GetString(0);
                var messageTypeName = reader.GetString(1);

                // Deserialize using the concrete type stored in the database
                var messageType = _typeResolver.Resolve(messageTypeName) ?? throw new InvalidOperationException($"Unable to resolve message type: {messageTypeName}");
                var message = _jsonSerializer.DeserializeFromString(payload, messageType, _jsonOptions);
                return message as IMessage;
            }

            return null;
        }
        finally
        {
            if (transaction == null && connection != null)
            {
                await connection.DisposeAsync();
            }
        }
    }
    /// <summary>
    /// Executes query async.
    /// </summary>

    public async Task<List<IMessage>> QueryAsync(MessageQuery query, CancellationToken cancellationToken = default)
    {
        if (query is null)
            throw new ArgumentNullException(nameof(query));

        var orderBy = ValidateOrderByColumn(query.OrderBy);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var whereClauses = new List<string> { "(expires_at IS NULL OR expires_at > NOW())" };
        var parameters = new List<NpgsqlParameter>();

        if (!string.IsNullOrEmpty(query.Collection))
        {
            whereClauses.Add("collection = @collection");
            parameters.Add(new NpgsqlParameter("collection", query.Collection));
        }

        if (query.FromTimestamp.HasValue)
        {
            whereClauses.Add("timestamp >= @from_timestamp");
            parameters.Add(new NpgsqlParameter("from_timestamp", query.FromTimestamp.Value.ToUniversalTime()));
        }

        if (query.ToTimestamp.HasValue)
        {
            whereClauses.Add("timestamp <= @to_timestamp");
            parameters.Add(new NpgsqlParameter("to_timestamp", query.ToTimestamp.Value.ToUniversalTime()));
        }

        if (!string.IsNullOrEmpty(query.ContentContains))
        {
            whereClauses.Add("payload::text ILIKE @content_contains");
            parameters.Add(new NpgsqlParameter("content_contains", $"%{query.ContentContains}%"));
        }

        var whereClause = string.Join(" AND ", whereClauses);
        var orderDirection = query.Ascending ? "ASC" : "DESC";
        var limit = query.Limit ?? query.MaxResults;
        var offset = query.Offset ?? 0;

        var sql = $"""
            SELECT payload, message_type FROM {_tableName}
            WHERE {whereClause}
            ORDER BY {orderBy} {orderDirection}
            LIMIT @limit OFFSET @offset
            """;

        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("offset", offset);

        foreach (var param in parameters)
        {
            command.Parameters.Add(param);
        }

        var messages = new List<IMessage>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var payload = reader.GetString(0);
            var messageTypeName = reader.GetString(1);

            // Deserialize using the concrete type stored in the database
            var messageType = _typeResolver.Resolve(messageTypeName) ?? throw new InvalidOperationException($"Unable to resolve message type: {messageTypeName}");
            var message = _jsonSerializer.DeserializeFromString(payload, messageType, _jsonOptions);
            if (message is IMessage imessage)
            {
                messages.Add(imessage);
            }
        }

        return messages;
    }
    /// <summary>
    /// Executes delete async.
    /// </summary>

    public async Task DeleteAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = $"DELETE FROM {_tableName} WHERE id = @id";

        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", messageId.ToString());

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
    /// <summary>
    /// Executes begin transaction async.
    /// </summary>

    public async Task<IStorageTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var transaction = await PostgreSqlCompat.BeginTransactionAsync(connection, IsolationLevel.ReadCommitted, cancellationToken);

        return new PostgreSqlStorageTransaction(connection, transaction);
    }
}

/// <summary>
/// PostgreSQL implementation of storage transaction
/// </summary>
public sealed class PostgreSqlStorageTransaction : IStorageTransaction
{
    /// <summary>
    /// Represents disposed.
    /// </summary>
    private bool _disposed;
    /// <summary>
    /// Gets connection.
    /// </summary>

    public NpgsqlConnection Connection { get; }
    /// <summary>
    /// Gets transaction.
    /// </summary>
    public NpgsqlTransaction Transaction { get; }
    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlStorageTransaction"/> class.
    /// </summary>

    public PostgreSqlStorageTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Transaction = transaction ?? throw new ArgumentNullException(nameof(transaction));
    }
    /// <summary>
    /// Executes commit async.
    /// </summary>

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(PostgreSqlStorageTransaction));

        await Transaction.CommitAsync(cancellationToken);
    }
    /// <summary>
    /// Executes rollback async.
    /// </summary>

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(PostgreSqlStorageTransaction));

        await Transaction.RollbackAsync(cancellationToken);
    }
    /// <summary>
    /// Executes dispose.
    /// </summary>

    public void Dispose()
    {
        if (_disposed)
            return;

        Transaction?.Dispose();
        Connection?.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
