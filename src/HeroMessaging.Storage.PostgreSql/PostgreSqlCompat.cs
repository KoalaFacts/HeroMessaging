using System.Data;
using Npgsql;

namespace HeroMessaging.Storage.PostgreSql;

internal static class PostgreSqlCompat
{
    public static TEnum ParseEnum<TEnum>(string value) where TEnum : struct, Enum
    {
#if NETSTANDARD2_0
        return (TEnum)Enum.Parse(typeof(TEnum), value);
#else
        return Enum.Parse<TEnum>(value);
#endif
    }

    public static void ThrowIfNegativeOrZero(int value, string paramName)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, paramName);
#else
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be greater than zero.");
        }
#endif
    }

    public static ValueTask<NpgsqlTransaction> BeginTransactionAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0
        return new ValueTask<NpgsqlTransaction>(connection.BeginTransaction());
#else
        return connection.BeginTransactionAsync(cancellationToken);
#endif
    }

    public static ValueTask<NpgsqlTransaction> BeginTransactionAsync(
        NpgsqlConnection connection,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
    {
#if NETSTANDARD2_0
        return new ValueTask<NpgsqlTransaction>(connection.BeginTransaction(isolationLevel));
#else
        return connection.BeginTransactionAsync(isolationLevel, cancellationToken);
#endif
    }
}
