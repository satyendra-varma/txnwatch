using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace TxnWatch.Kafka;

/// <summary>
/// W3C Trace Context header value: version-traceid-parentid-flags. Each transaction starts a new trace
/// (it has no upstream caller); "01" marks it sampled. M3 replaces this with a real Activity.
/// </summary>
public static class TraceParent
{
    public static string NewRoot() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";

    /// <summary>
    /// The 32-hex trace id from a traceparent value, parsed by the BCL's own W3C parser
    /// (<see cref="ActivityContext.TryParse(string, string, out ActivityContext)"/>).
    /// </summary>
    public static bool TryGetTraceId(string? traceParent, [NotNullWhen(true)] out string? traceId)
    {
        if (traceParent is not null && ActivityContext.TryParse(traceParent, null, out var context))
        {
            traceId = context.TraceId.ToHexString();
            return true;
        }

        traceId = null;
        return false;
    }
}
