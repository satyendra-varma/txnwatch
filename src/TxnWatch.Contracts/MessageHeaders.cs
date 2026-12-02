namespace TxnWatch.Contracts;

/// <summary>Kafka header names carried on every <see cref="TransactionEvent"/>.</summary>
public static class MessageHeaders
{
    /// <summary>W3C Trace Context, e.g. <c>00-{trace-id}-{span-id}-01</c>. A new trace per transaction.</summary>
    public const string TraceParent = "traceparent";

    /// <summary>
    /// Which generated scenario produced the message (see <see cref="ScenarioNames"/>). Ground truth for
    /// measuring what the monitor catches. The monitor must NEVER read it for detection.
    /// </summary>
    public const string DemoScenario = "x-demo-scenario";
}
