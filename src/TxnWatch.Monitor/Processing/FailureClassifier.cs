using System.Net.Sockets;
using Npgsql;

namespace TxnWatch.Monitor.Processing;

/// <summary>What a processing failure says about the world.</summary>
internal enum FailureKind
{
    /// <summary>
    /// The environment is broken (database down, unreachable, refusing logins, schema missing). Every message
    /// would fail the same way, so the monitor pauses and retries the same message later. Never dead-lettered:
    /// a broken environment is not a bad message.
    /// </summary>
    Outage,

    /// <summary>
    /// Something about this message makes processing fail (the database rejects its data, or an unexpected
    /// exception). Retried a few times, then dead-lettered so the partition keeps moving.
    /// </summary>
    MessageFailure,
}

/// <summary>
/// Sorts exceptions from processing into <see cref="FailureKind"/>, mostly by PostgreSQL SQLSTATE class.
/// The table and its reasons are in BUILD_NOTES ("Failure classification").
/// </summary>
internal static class FailureClassifier
{
    /// <summary>
    /// Worth retrying right away (the Polly pipeline): connection loss, timeouts, the server starting or
    /// shutting down, out of resources, serialization failures and deadlocks.
    /// </summary>
    public static bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        foreach (var ex in Chain(exception))
        {
            switch (ex)
            {
                case PostgresException pg:
                    return pg.IsTransient || IsTransientSqlState(pg.SqlState);
                case NpgsqlException npgsql when npgsql.IsTransient:
                case TimeoutException:
                case SocketException:
                case IOException:
                    return true;
            }
        }

        return false;
    }

    public static FailureKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (IsTransient(exception))
        {
            return FailureKind.Outage;
        }

        foreach (var ex in Chain(exception))
        {
            switch (ex)
            {
                // The server rejected the statement: what kind of rejection decides.
                case PostgresException pg:
                    return IsEnvironmentSqlState(pg.SqlState) ? FailureKind.Outage : FailureKind.MessageFailure;

                // A client-side database error that isn't about a statement (bad connection string, missing
                // password, protocol error) is about the environment, never about this message.
                case NpgsqlException:
                    return FailureKind.Outage;
            }
        }

        return FailureKind.MessageFailure;
    }

    /// <summary>
    /// 08 connection, 53 insufficient resources, 57P operator intervention, 40001/40P01 concurrency, 55P03 lock not
    /// available (lock_timeout), 57014 query cancelled (statement_timeout, or an operator's pg_cancel_backend). The
    /// last two are the server's own timeouts: the same thing as a client-side <see cref="TimeoutException"/>, which
    /// is transient too. A cancellation the monitor asked for arrives as an OperationCanceledException and never
    /// gets here.
    /// </summary>
    internal static bool IsTransientSqlState(string? sqlState) =>
        sqlState is not null
        && (sqlState.StartsWith("08", StringComparison.Ordinal)
            || sqlState.StartsWith("53", StringComparison.Ordinal)
            || sqlState.StartsWith("57P", StringComparison.Ordinal)
            || sqlState is "40001" or "40P01" or "55P03" or "57014");

    /// <summary>
    /// 28 authorization, 3D000 no such database, 42 schema errors (missing table or column), 25006 read-only
    /// transaction (connected to a standby, e.g. after a failover, or the database was set read-only).
    /// </summary>
    internal static bool IsEnvironmentSqlState(string? sqlState) =>
        sqlState is not null
        && (sqlState.StartsWith("28", StringComparison.Ordinal)
            || sqlState is "3D000" or "25006"
            || sqlState.StartsWith("42", StringComparison.Ordinal));

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            yield return current;

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.Reverse())
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }
    }
}
