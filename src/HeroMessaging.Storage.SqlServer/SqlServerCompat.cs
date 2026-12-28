using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace HeroMessaging.Storage.SqlServer;

internal static class SqlServerCompat
{
    public static void ThrowIfNull(object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(argument, paramName);
#else
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }
#endif
    }

    public static TEnum ParseEnum<TEnum>(string value) where TEnum : struct, Enum =>
#if NETSTANDARD2_0
        (TEnum)Enum.Parse(typeof(TEnum), value);
#else
        Enum.Parse<TEnum>(value);
#endif

    public static ValueTask<SqlTransaction> BeginTransactionAsync(
        SqlConnection connection,
        CancellationToken cancellationToken = default) =>
        BeginTransactionAsync(connection, IsolationLevel.Unspecified, cancellationToken);

#if NETSTANDARD2_0
    public static ValueTask<SqlTransaction> BeginTransactionAsync(
        SqlConnection connection,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<SqlTransaction>(connection.BeginTransaction(isolationLevel));
    }
#else
    public static async ValueTask<SqlTransaction> BeginTransactionAsync(
        SqlConnection connection,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default) =>
        (SqlTransaction)await connection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
#endif

    public static Task CommitAsync(SqlTransaction transaction, CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0
        transaction.Commit();
        return Task.CompletedTask;
#else
        return transaction.CommitAsync(cancellationToken);
#endif
    }

    public static Task RollbackAsync(SqlTransaction transaction, CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0
        transaction.Rollback();
        return Task.CompletedTask;
#else
        return transaction.RollbackAsync(cancellationToken);
#endif
    }

    public static Task SaveAsync(SqlTransaction transaction, string savepointName, CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0 || NETSTANDARD2_1
        transaction.Save(savepointName);
        return Task.CompletedTask;
#else
        return transaction.SaveAsync(savepointName, cancellationToken);
#endif
    }

    public static Task RollbackAsync(SqlTransaction transaction, string savepointName, CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0 || NETSTANDARD2_1
        transaction.Rollback(savepointName);
        return Task.CompletedTask;
#else
        return transaction.RollbackAsync(savepointName, cancellationToken);
#endif
    }

    public static ValueTask DisposeAsync(SqlConnection connection)
    {
#if NETSTANDARD2_0
        connection.Dispose();
        return default;
#else
        return connection.DisposeAsync();
#endif
    }

    public static ValueTask DisposeAsync(SqlTransaction transaction)
    {
#if NETSTANDARD2_0
        transaction.Dispose();
        return default;
#else
        return transaction.DisposeAsync();
#endif
    }

    public static Task CloseAsync(SqlConnection connection)
    {
#if NETSTANDARD2_0
        connection.Close();
        return Task.CompletedTask;
#else
        return connection.CloseAsync();
#endif
    }

    public static Task CloseAsync(SqlDataReader reader)
    {
#if NETSTANDARD2_0
        reader.Close();
        return Task.CompletedTask;
#else
        return reader.CloseAsync();
#endif
    }
}
