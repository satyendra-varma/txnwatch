using Serilog;
using Serilog.Events;
using TxnWatch.Api.Security;

namespace TxnWatch.Api;

/// <summary>The request log line: what's logged, and at which level.</summary>
internal static class RequestLogging
{
    /// <summary>
    /// Health probes at Verbose (filtered out): M6's probes every few seconds mustn't eat the Splunk licence. Server
    /// errors at Error, everything else at Information, 401s and 403s included (each is an expected answer).
    /// </summary>
    public static LogEventLevel GetLevel(HttpContext context, double elapsedMs, Exception? exception)
    {
        if (context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase))
        {
            return LogEventLevel.Verbose;
        }

        return exception is not null || context.Response.StatusCode >= StatusCodes.Status500InternalServerError
            ? LogEventLevel.Error
            : LogEventLevel.Information;
    }

    /// <summary>The caller's object id, never their name or email. Absent for anonymous or rejected requests.</summary>
    public static void Enrich(IDiagnosticContext diagnostics, HttpContext context)
    {
        if (Guid.TryParse(context.User.FindFirst(Entra.Claims.ObjectId)?.Value, out var oid))
        {
            diagnostics.Set("UserOid", oid);
        }
    }
}
