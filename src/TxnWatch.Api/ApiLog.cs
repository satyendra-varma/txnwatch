namespace TxnWatch.Api;

/// <summary>
/// The API's own log events, EventIds 4000–4099 (the generator uses 1000s, the monitor 2000s–3000s, Observability 9000s).
/// What never goes into a log: a token, a person's name, an email, the text of a close reason.
/// </summary>
internal static partial class ApiLog
{
    /// <summary>The exception type only, e.g. SecurityTokenExpiredException: never the token, never the message.</summary>
    [LoggerMessage(EventId = 4003, Level = LogLevel.Information, Message = "Bearer token rejected: {FailureType}")]
    public static partial void TokenRejected(this ILogger logger, string failureType);

    [LoggerMessage(EventId = 4005, Level = LogLevel.Warning,
        Message = "Database schema is behind: {PendingCount} migration(s) pending ({PendingMigrations}). The API never migrates: start the Monitor in Development, or run the migration bundle. /health/ready reports Unhealthy until then")]
    public static partial void DatabaseSchemaBehind(this ILogger logger, int pendingCount, string pendingMigrations);

    [LoggerMessage(EventId = 4006, Level = LogLevel.Information, Message = "Database schema ready: {AppliedCount} migrations applied, latest {LatestMigration}")]
    public static partial void DatabaseSchemaReady(this ILogger logger, int appliedCount, string latestMigration);

    [LoggerMessage(EventId = 4007, Level = LogLevel.Warning,
        Message = "Database schema check at startup failed: {Error}. The API keeps running; /health/ready reports Unhealthy until the database answers")]
    public static partial void DatabaseSchemaCheckFailed(this ILogger logger, string error);
}
