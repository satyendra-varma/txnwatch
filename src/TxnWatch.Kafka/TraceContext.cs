using System.Diagnostics;
using Confluent.Kafka;

namespace TxnWatch.Kafka;

/// <summary>
/// W3C Trace Context over Kafka headers: <c>traceparent</c> (version-traceid-spanid-flags) and <c>tracestate</c>.
/// Kafka, unlike MassTransit, carries no trace for you: the producer writes the headers, the consumer reads them
/// and starts its own activity with the producer's span as the parent. One TraceId then follows the transaction.
/// Both directions go through <see cref="DistributedContextPropagator.Current"/>, the BCL's W3C propagator (the
/// same one HttpClient and ASP.NET Core use), so the header format is never written by hand.
/// </summary>
public static class TraceContext
{
    /// <summary>Writes <paramref name="activity"/>'s context as <c>traceparent</c> (and <c>tracestate</c> if any).</summary>
    /// <returns>False when there is no activity (nobody listens to the ActivitySource), so nothing was written.</returns>
    public static bool Inject(Activity? activity, Headers headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (activity is null)
        {
            return false;
        }

        DistributedContextPropagator.Current.Inject(activity, headers, static (carrier, name, value) =>
        {
            if (carrier is Headers h && value is not null)
            {
                h.AddString(name, value);
            }
        });
        return true;
    }

    /// <summary>
    /// The remote parent from the last <c>traceparent</c> header (and the last <c>tracestate</c>), parsed by the
    /// BCL's own W3C parser. False when the header is missing or garbled: the caller then starts a new root trace.
    /// </summary>
    public static bool TryExtract(Headers? headers, out ActivityContext context)
    {
        context = default;
        if (headers is null)
        {
            return false;
        }

        DistributedContextPropagator.Current.ExtractTraceIdAndState(headers, static (object? carrier, string name,
            out string? value, out IEnumerable<string>? values) =>
        {
            values = null;
            value = (carrier as Headers).GetLastString(name);
        }, out var traceParent, out var traceState);

        return traceParent is not null
            && ActivityContext.TryParse(traceParent, traceState, isRemote: true, out context)
            && context.TraceId != default;
    }
}
