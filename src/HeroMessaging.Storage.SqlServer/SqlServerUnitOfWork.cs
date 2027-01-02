using System.Data;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using HeroMessaging.Abstractions.Storage;
using HeroMessaging.Utilities;
using Microsoft.Data.SqlClient;

namespace HeroMessaging.Storage.SqlServer;

/// <summary>
/// SQL Server implementation of the Unit of Work pattern
/// </summary>
public class SqlServerUnitOfWork : IUnitOfWork
{
    private readonly SqlConnection _connection;
    private SqlTransaction? _transaction;
    private readonly List<string> _savepoints = [];
    private bool _disposed;
    private readonly TimeProvider _timeProvider;
    private readonly IJsonSerializer _jsonSerializer;

    private readonly Lazy<IOutboxStorage> _outboxStorage;
    private readonly Lazy<IInboxStorage> _inboxStorage;
    private readonly Lazy<IQueueStorage> _queueStorage;
    private readonly Lazy<IMessageStorage> _messageStorage;
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerUnitOfWork"/> class.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback JSON serializer and message type resolver use reflection. Use the constructor accepting IJsonSerializer and IMessageTypeResolver for NativeAOT.")]
    [RequiresDynamicCode("Fallback JSON serializer uses reflection. Use the constructor accepting IJsonSerializer and IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerUnitOfWork(string connectionString, TimeProvider timeProvider, IJsonSerializer? jsonSerializer = null)
    {
        _connection = new SqlConnection(connectionString);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? new DefaultJsonSerializer(new DefaultBufferPoolManager());

        // Initialize storage implementations lazily with the shared connection/transaction
        _outboxStorage = new Lazy<IOutboxStorage>(() => new SqlServerOutboxStorage(_connection, _transaction, _timeProvider, _jsonSerializer));
        _inboxStorage = new Lazy<IInboxStorage>(() => new SqlServerInboxStorage(_connection, _transaction, _timeProvider, _jsonSerializer));
        _queueStorage = new Lazy<IQueueStorage>(() => new SqlServerQueueStorage(_connection, _transaction, _timeProvider, _jsonSerializer));
        _messageStorage = new Lazy<IMessageStorage>(() => new SqlServerMessageStorage(_connection, _transaction, _timeProvider, _jsonSerializer));
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="SqlServerUnitOfWork"/> with explicit serializer and message type resolver.
    /// </summary>
    public SqlServerUnitOfWork(string connectionString, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver)
    {
        _connection = new SqlConnection(connectionString);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
        if (typeResolver is null) throw new ArgumentNullException(nameof(typeResolver));

        _outboxStorage = new Lazy<IOutboxStorage>(() => new SqlServerOutboxStorage(_connection, _transaction, _timeProvider, _jsonSerializer, typeResolver));
        _inboxStorage = new Lazy<IInboxStorage>(() => new SqlServerInboxStorage(_connection, _transaction, _timeProvider, _jsonSerializer, typeResolver));
        _queueStorage = new Lazy<IQueueStorage>(() => new SqlServerQueueStorage(_connection, _transaction, _timeProvider, _jsonSerializer, typeResolver));
        _messageStorage = new Lazy<IMessageStorage>(() => new SqlServerMessageStorage(_connection, _transaction, _timeProvider, _jsonSerializer, typeResolver));
    }
    /// <summary>
    /// Gets isolation level.
    /// </summary>

    public IsolationLevel IsolationLevel => _transaction?.IsolationLevel ?? IsolationLevel.Unspecified;
    /// <summary>
    /// Gets is transaction active.
    /// </summary>
    public bool IsTransactionActive => _transaction != null && _connection.State == ConnectionState.Open;
    /// <summary>
    /// Gets outbox storage.
    /// </summary>

    public IOutboxStorage OutboxStorage => _outboxStorage.Value;
    /// <summary>
    /// Gets inbox storage.
    /// </summary>
    public IInboxStorage InboxStorage => _inboxStorage.Value;
    /// <summary>
    /// Gets queue storage.
    /// </summary>
    public IQueueStorage QueueStorage => _queueStorage.Value;
    /// <summary>
    /// Gets message storage.
    /// </summary>
    public IMessageStorage MessageStorage => _messageStorage.Value;
    /// <summary>
    /// Executes begin transaction async.
    /// </summary>

    public async Task BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default)
    {
        if (_transaction != null)
        {
            throw new InvalidOperationException("Transaction is already active");
        }

        if (_connection.State != ConnectionState.Open)
        {
            await _connection.OpenAsync(cancellationToken);
        }

        _transaction = await SqlServerCompat.BeginTransactionAsync(_connection, isolationLevel, cancellationToken);
    }
    /// <summary>
    /// Executes commit async.
    /// </summary>

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction == null)
        {
            throw new InvalidOperationException("No active transaction to commit");
        }

        try
        {
            await SqlServerCompat.CommitAsync(_transaction, cancellationToken);
        }
        finally
        {
            await SqlServerCompat.DisposeAsync(_transaction);
            _transaction = null;
            _savepoints.Clear();
        }
    }
    /// <summary>
    /// Executes rollback async.
    /// </summary>

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction == null)
        {
            throw new InvalidOperationException("No active transaction to rollback");
        }

        try
        {
            await SqlServerCompat.RollbackAsync(_transaction, cancellationToken);
        }
        finally
        {
            await SqlServerCompat.DisposeAsync(_transaction);
            _transaction = null;
            _savepoints.Clear();
        }
    }
    /// <summary>
    /// Executes savepoint async.
    /// </summary>

    public async Task SavepointAsync(string savepointName, CancellationToken cancellationToken = default)
    {
        if (_transaction == null)
        {
            throw new InvalidOperationException("No active transaction for savepoint");
        }

        if (string.IsNullOrWhiteSpace(savepointName))
        {
            throw new ArgumentException("Savepoint name cannot be null or empty", nameof(savepointName));
        }

        if (_savepoints.Contains(savepointName))
        {
            throw new InvalidOperationException($"Savepoint '{savepointName}' already exists");
        }

        await SqlServerCompat.SaveAsync(_transaction, savepointName, cancellationToken);
        _savepoints.Add(savepointName);
    }
    /// <summary>
    /// Executes rollback to savepoint async.
    /// </summary>

    public async Task RollbackToSavepointAsync(string savepointName, CancellationToken cancellationToken = default)
    {
        if (_transaction == null)
        {
            throw new InvalidOperationException("No active transaction for savepoint rollback");
        }

        if (!_savepoints.Contains(savepointName))
        {
            throw new InvalidOperationException($"Savepoint '{savepointName}' does not exist");
        }

        await SqlServerCompat.RollbackAsync(_transaction, savepointName, cancellationToken);

        // Remove this savepoint and all later ones
        var index = _savepoints.IndexOf(savepointName);
        _savepoints.RemoveRange(index, _savepoints.Count - index);
    }
    /// <summary>
    /// Executes dispose async.
    /// </summary>

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        try
        {
            if (_transaction != null)
            {
                await SqlServerCompat.RollbackAsync(_transaction);
                await SqlServerCompat.DisposeAsync(_transaction);
            }
        }
        catch
        {
            // Ignore exceptions during dispose
        }
        finally
        {
            if (_connection?.State == ConnectionState.Open)
            {
                await SqlServerCompat.CloseAsync(_connection);
            }
            _connection?.Dispose();
            _disposed = true;
        }
    }
}

/// <summary>
/// Factory for creating SQL Server unit of work instances
/// </summary>
public class SqlServerUnitOfWorkFactory : IUnitOfWorkFactory
{
    private readonly Func<SqlServerUnitOfWork> _createUnitOfWork;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerUnitOfWorkFactory"/> class using reflection-based defaults.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Fallback JSON serializer and message type resolver use reflection. Use the constructor accepting IJsonSerializer and IMessageTypeResolver for NativeAOT.")]
    [RequiresDynamicCode("Fallback JSON serializer uses reflection. Use the constructor accepting IJsonSerializer and IMessageTypeResolver for NativeAOT.")]
#endif
    public SqlServerUnitOfWorkFactory(string connectionString, TimeProvider timeProvider)
    {
        var connStr = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        if (timeProvider is null) throw new ArgumentNullException(nameof(timeProvider));
        _createUnitOfWork = () => new SqlServerUnitOfWork(connStr, timeProvider);
    }

    /// <summary>
    /// Initializes a NativeAOT-compatible <see cref="SqlServerUnitOfWorkFactory"/> with explicit dependencies.
    /// </summary>
    public SqlServerUnitOfWorkFactory(string connectionString, TimeProvider timeProvider, IJsonSerializer jsonSerializer, IMessageTypeResolver typeResolver)
    {
        var connStr = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        if (timeProvider is null) throw new ArgumentNullException(nameof(timeProvider));
        if (jsonSerializer is null) throw new ArgumentNullException(nameof(jsonSerializer));
        if (typeResolver is null) throw new ArgumentNullException(nameof(typeResolver));
        _createUnitOfWork = () => new SqlServerUnitOfWork(connStr, timeProvider, jsonSerializer, typeResolver);
    }

    /// <summary>
    /// Executes create async.
    /// </summary>
    public async Task<IUnitOfWork> CreateAsync(CancellationToken cancellationToken = default)
    {
        var unitOfWork = _createUnitOfWork();
        await unitOfWork.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        return unitOfWork;
    }

    /// <summary>
    /// Executes create async.
    /// </summary>
    public async Task<IUnitOfWork> CreateAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
    {
        var unitOfWork = _createUnitOfWork();
        await unitOfWork.BeginTransactionAsync(isolationLevel, cancellationToken);
        return unitOfWork;
    }
}
