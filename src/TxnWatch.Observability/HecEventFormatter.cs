using System.Globalization;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;
using Serilog.Formatting.Json;

namespace TxnWatch.Observability;

/// <summary>
/// TxnWatch's log schema in Splunk: one HEC event per log event, an explicit contract (pinned by a golden-file
/// test, like the Kafka message). The envelope carries Splunk's metadata; <c>event</c> carries the log event.
/// <code>
/// {"time":1796516941.123,"host":"…","source":"txnwatch-monitor","sourcetype":"txnwatch:log","index":"txnwatch",
///  "fields":{"service":"txnwatch-monitor","environment":"Development"},
///  "event":{"Level":"Information","EventId":3301,"EventName":"AlertRaised","Message":"…","TraceId":"…","SpanId":"…",
///           "SourceContext":"…","Exception":"…", …every other property…}}
/// </code>
/// <list type="bullet">
/// <item><c>fields</c> are HEC <b>indexed fields</b>: <c>service=…</c> and <c>tstats</c> work without parsing JSON.</item>
/// <item>EventName (MEL's EventId.Name, i.e. the [LoggerMessage] method name) identifies the event type, so the
/// message template is not sent: every byte counts against a volume-based licence. MessageContext is console-only.</item>
/// <item>Message is rendered with masked properties (the masking enricher ran first), and masked once more here as a
/// safety net, as is the exception text.</item>
/// </list>
/// </summary>
public sealed class HecEventFormatter : ITextFormatter
{
    private static readonly HashSet<string> HandledProperties = new(StringComparer.Ordinal)
    {
        "EventId", "SourceContext",

        // The console template's suffix; the same facts are separate properties already.
        "MessageContext",
    };

    private readonly string host;
    private readonly string service;
    private readonly string environment;
    private readonly string index;
    private readonly string sourceType;
    // :l, not :lj. :j would render every non-string scalar as JSON, so a Guid would show up quoted in the text
    // ("Delivered \"01a2...\" for ..."). The structured values are in the event's own fields anyway.
    private readonly MessageTemplateTextFormatter messageFormatter = new("{Message:l}", CultureInfo.InvariantCulture);
    private readonly JsonValueFormatter valueFormatter = new(typeTagName: null);

    public HecEventFormatter(string host, string service, string environment, string index, string sourceType)
    {
        this.host = host;
        this.service = service;
        this.environment = environment;
        this.index = index;
        this.sourceType = sourceType;
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        output.Write("{\"time\":");
        output.Write((logEvent.Timestamp.ToUnixTimeMilliseconds() / 1000m).ToString("0.000", CultureInfo.InvariantCulture));
        WriteMember(output, "host", host);
        WriteMember(output, "source", service);
        WriteMember(output, "sourcetype", sourceType);
        WriteMember(output, "index", index);
        output.Write(",\"fields\":{\"service\":");
        JsonValueFormatter.WriteQuotedJsonString(service, output);
        output.Write(",\"environment\":");
        JsonValueFormatter.WriteQuotedJsonString(environment, output);
        output.Write("},\"event\":{\"Level\":");
        JsonValueFormatter.WriteQuotedJsonString(logEvent.Level.ToString(), output);

        if (EventIdOf(logEvent) is { } eventIdInfo)
        {
            if (eventIdInfo.Id is { } eventId)
            {
                output.Write(",\"EventId\":");
                output.Write(eventId.ToString(CultureInfo.InvariantCulture));
            }

            if (eventIdInfo.Name is { } eventName)
            {
                WriteMember(output, "EventName", eventName);
            }
        }

        using (var message = new StringWriter(CultureInfo.InvariantCulture))
        {
            messageFormatter.Format(logEvent, message);
            WriteMember(output, "Message", AccountIdMasking.MaskText(message.ToString()));
        }

        if (logEvent.TraceId is { } traceId)
        {
            WriteMember(output, "TraceId", traceId.ToHexString());
        }

        if (logEvent.SpanId is { } spanId)
        {
            WriteMember(output, "SpanId", spanId.ToHexString());
        }

        if (logEvent.Properties.TryGetValue("SourceContext", out var sourceContext) && sourceContext is ScalarValue { Value: string context })
        {
            WriteMember(output, "SourceContext", context);
        }

        if (logEvent.Exception is { } exception)
        {
            WriteMember(output, "Exception", AccountIdMasking.MaskText(exception.ToString()));
        }

        foreach (var (name, value) in logEvent.Properties)
        {
            if (HandledProperties.Contains(name) || name is "TraceId" or "SpanId" or "Level" or "Message" or "EventName" or "Exception")
            {
                continue;
            }

            output.Write(',');
            JsonValueFormatter.WriteQuotedJsonString(name, output);
            output.Write(':');
            valueFormatter.Format(value, output);
        }

        output.Write("}}");
        output.Write('\n');
    }

    /// <summary>MEL's EventId arrives as a structure { Id, Name } (Serilog.Extensions.Logging); a plain int is accepted too.</summary>
    private static (int? Id, string? Name)? EventIdOf(LogEvent logEvent)
    {
        if (!logEvent.Properties.TryGetValue("EventId", out var value))
        {
            return null;
        }

        switch (value)
        {
            case StructureValue structure:
                int? id = null;
                string? name = null;
                foreach (var p in structure.Properties)
                {
                    if (p is { Name: "Id", Value: ScalarValue { Value: int i } })
                    {
                        id = i;
                    }
                    else if (p is { Name: "Name", Value: ScalarValue { Value: string n } })
                    {
                        name = n;
                    }
                }

                return (id, name);

            case ScalarValue { Value: int plain }:
                return (plain, null);

            default:
                return null;
        }
    }

    private static void WriteMember(TextWriter output, string name, string value)
    {
        output.Write(',');
        JsonValueFormatter.WriteQuotedJsonString(name, output);
        output.Write(':');
        JsonValueFormatter.WriteQuotedJsonString(value, output);
    }
}
