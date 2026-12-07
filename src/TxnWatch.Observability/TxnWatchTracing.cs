using System.Diagnostics;

namespace TxnWatch.Observability;

/// <summary>
/// The one <see cref="ActivitySource"/> both apps start their spans from: "publish transactions" in the generator,
/// "process transactions" in the monitor. Its Activity is the single source of the TraceId that logs, Kafka headers
/// and database rows carry.
/// </summary>
public static class TxnWatchTracing
{
    public const string SourceName = "TxnWatch";

    private static readonly Lock Gate = new();
    private static ActivityListener? listener;

    public static ActivitySource Source { get; } = new(SourceName);

    /// <summary>
    /// <see cref="ActivitySource.StartActivity(string, ActivityKind)"/> returns null when nobody listens: no Activity,
    /// no TraceId, and no traceparent to inject. The OpenTelemetry SDK is such a listener; this process has no span
    /// exporter yet (APM isn't built), so it registers its own: every TxnWatch activity is created and marked
    /// recorded, which keeps the W3C sampled flag (<c>-01</c>) on the traceparent header. Idempotent.
    /// </summary>
    public static void EnsureListening()
    {
        if (Volatile.Read(ref listener) is not null)
        {
            return;
        }

        lock (Gate)
        {
            if (listener is not null)
            {
                return;
            }

            var created = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(created);
            Volatile.Write(ref listener, created);
        }
    }
}
