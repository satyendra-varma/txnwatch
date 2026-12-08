using TxnWatch.Domain.Rules;

namespace TxnWatch.Api;

/// <summary>
/// The API's own log events, EventIds 4000–4099 (the generator uses 1000s, the monitor 2000s–3000s, Observability 9000s).
/// What never goes into a log: a token, a person's name, an email, the text of a close reason.
/// </summary>
internal static partial class ApiLog
{
    /// <summary>
    /// The review, as a Splunk event. <c>AlertTraceId</c> is the TraceId of the transaction that raised the alert, so the
    /// saved search "follow a trace" for that id shows the transaction's journey and, here, its review. The reason's
    /// length only: its text can hold customer details.
    /// </summary>
    [LoggerMessage(EventId = 4001, Level = LogLevel.Information,
        Message = "Alert {AlertId} closed as {Outcome} by {ReviewerOid} (alert trace {AlertTraceId}, reason {ReasonLength} characters)")]
    public static partial void AlertClosed(this ILogger logger, Guid alertId, AlertOutcome outcome, Guid reviewerOid, string? alertTraceId, int reasonLength);

    /// <summary>A close that lost: someone else had closed the alert (409).</summary>
    [LoggerMessage(EventId = 4002, Level = LogLevel.Information, Message = "Alert {AlertId} was already closed: {ReviewerOid} tried, {ClosedByOid} had closed it")]
    public static partial void AlertAlreadyClosed(this ILogger logger, Guid alertId, Guid reviewerOid, Guid closedByOid);

    /// <summary>The exception type only, e.g. SecurityTokenExpiredException: never the token, never the message.</summary>
    [LoggerMessage(EventId = 4003, Level = LogLevel.Information, Message = "Bearer token rejected: {FailureType}")]
    public static partial void TokenRejected(this ILogger logger, string failureType);

    /// <summary>A valid token with no usable <c>oid</c> tried to close an alert: refused (403), because who closed it can't be recorded.</summary>
    [LoggerMessage(EventId = 4004, Level = LogLevel.Warning, Message = "A token without a valid object id (oid) tried to close alert {AlertId}: refused")]
    public static partial void TokenWithoutObjectId(this ILogger logger, Guid alertId);

    [LoggerMessage(EventId = 4005, Level = LogLevel.Warning,
        Message = "Database schema is behind: {PendingCount} migration(s) pending ({PendingMigrations}). The API never migrates: start the Monitor in Development, or run the migration bundle. /health/ready reports Unhealthy until then")]
    public static partial void DatabaseSchemaBehind(this ILogger logger, int pendingCount, string pendingMigrations);

    [LoggerMessage(EventId = 4006, Level = LogLevel.Information, Message = "Database schema ready: {AppliedCount} migrations applied, latest {LatestMigration}")]
    public static partial void DatabaseSchemaReady(this ILogger logger, int appliedCount, string latestMigration);

    [LoggerMessage(EventId = 4007, Level = LogLevel.Warning,
        Message = "Database schema check at startup failed: {Error}. The API keeps running; /health/ready reports Unhealthy until the database answers")]
    public static partial void DatabaseSchemaCheckFailed(this ILogger logger, string error);
}
