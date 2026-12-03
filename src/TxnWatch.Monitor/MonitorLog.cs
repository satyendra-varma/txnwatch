using Microsoft.Extensions.Logging;

namespace TxnWatch.Monitor;

/// <summary>
/// Every log event the monitor writes, source-generated like the generator's: stable EventIds, no cost
/// when a level is off, and named properties that stay structured fields for any sink.
/// EventIds: 31xx database, 32xx consumer and rebalancing, 33xx processing, 34xx dead letters,
/// 35xx outage, 36xx stats and shutdown, 39xx Kafka client.
/// </summary>
internal static partial class MonitorLog
{
    [LoggerMessage(EventId = 3100, Level = LogLevel.Information,
        Message = "Database ready ({Environment}): {AppliedCount} migrations applied, latest {LatestMigration}")]
    public static partial void DatabaseReady(this ILogger logger, string environment, int appliedCount, string latestMigration);

    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning,
        Message = "PostgreSQL is not reachable yet (attempt {Attempt}): {Reason}. Retrying in {Delay}")]
    public static partial void DatabaseNotReady(this ILogger logger, int attempt, TimeSpan delay, string reason);
}
