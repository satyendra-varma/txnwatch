using System.Diagnostics;

namespace TxnWatch.Generator.Kafka;

/// <summary>
/// W3C Trace Context header value: version-traceid-parentid-flags. Each transaction starts a new trace
/// (it has no upstream caller); "01" marks it sampled. M3 replaces this with a real Activity.
/// </summary>
internal static class TraceParent
{
    public static string NewRoot() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";
}
