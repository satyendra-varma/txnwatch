using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Serilog.Events;
using Serilog.Parsing;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// The HEC event is TxnWatch's log schema in Splunk, and the saved searches and the dashboard depend on it. The golden
/// file pins it byte for byte, the same way the Kafka message is pinned: a changed field name fails here, not in Splunk.
/// </summary>
public class HecEventFormatterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 10, 29, 1, 123, TimeSpan.Zero);
    private static readonly Guid TransactionId = Guid.Parse("7d0c5a4e-0b0a-4f55-9c47-5c8f0a3f2e11");

    private static HecEventFormatter Formatter() =>
        new("test-host", "txnwatch-monitor", "Development", "txnwatch", "txnwatch:log");

    private static LogEvent Event(string template, Exception? exception = null, params LogEventProperty[] properties) =>
        new(At, LogEventLevel.Information, exception, new MessageTemplateParser().Parse(template), properties,
            ActivityTraceId.CreateFromString("4bf92f3577b34da6a3ce929d0e0e4736"), ActivitySpanId.CreateFromString("00f067aa0ba902b7"));

    private static LogEventProperty Prop(string name, object? value) => new(name, new ScalarValue(value));

    private static LogEvent GoldenEvent() => Event(
        "ALERT {RuleId} for {AccountId} tx {TransactionId}",
        new InvalidOperationException("Account ACC-123456 could not be locked"),
        new LogEventProperty("EventId", new StructureValue([Prop("Id", 3301), Prop("Name", "AlertRaised")])),
        Prop("SourceContext", "TxnWatch.Monitor.MonitorLog"),
        Prop("RuleId", "STRUCTURING"),
        Prop("AccountId", "****3456"),
        Prop("TransactionId", TransactionId),
        Prop("Partition", 2),
        Prop("Offset", 17L),
        new LogEventProperty("Amount", new StructureValue([Prop("Currency", "CAD"), Prop("Value", 9500.50m)])),
        Prop("MessageContext", " [p2@17 ****3456]"));

    private static string Render(LogEvent logEvent)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Formatter().Format(logEvent, writer);
        return writer.ToString();
    }

    [Fact]
    public void GoldenEvent_MatchesTheGoldenFileExactly()
    {
        var golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Observability", "golden", "hec-event.json"));

        Assert.Equal(golden, Render(GoldenEvent()));
    }

    [Fact]
    public void Output_IsOneJsonDocument_EndingInExactlyOneNewline()
    {
        var text = Render(GoldenEvent());

        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        Assert.Single(text, '\n');
        using var json = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
    }

    [Fact]
    public void Envelope_CarriesSplunkMetadata_AndIndexedFields()
    {
        using var json = JsonDocument.Parse(Render(GoldenEvent()));
        var root = json.RootElement;

        Assert.Equal("test-host", root.GetProperty("host").GetString());
        Assert.Equal("txnwatch-monitor", root.GetProperty("source").GetString());
        Assert.Equal("txnwatch:log", root.GetProperty("sourcetype").GetString());
        Assert.Equal("txnwatch", root.GetProperty("index").GetString());
        Assert.Equal("txnwatch-monitor", root.GetProperty("fields").GetProperty("service").GetString());
        Assert.Equal("Development", root.GetProperty("fields").GetProperty("environment").GetString());
    }

    [Fact]
    public void Time_IsEpochSecondsWithMilliseconds()
    {
        var text = Render(GoldenEvent());
        using var json = JsonDocument.Parse(text);

        var expected = (At.ToUnixTimeMilliseconds() / 1000m).ToString("0.000", CultureInfo.InvariantCulture);
        Assert.Equal("1796466541.123", expected);
        Assert.Contains($"\"time\":{expected},", text, StringComparison.Ordinal);
        Assert.Equal(1796466541.123, json.RootElement.GetProperty("time").GetDouble(), 3);
    }

    [Fact]
    public void Event_CarriesNameIdTraceAndSpan_ButNotTheMelEventIdStructure()
    {
        using var json = JsonDocument.Parse(Render(GoldenEvent()));
        var e = json.RootElement.GetProperty("event");

        Assert.Equal("Information", e.GetProperty("Level").GetString());
        Assert.Equal(3301, e.GetProperty("EventId").GetInt32());
        Assert.Equal("AlertRaised", e.GetProperty("EventName").GetString());
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", e.GetProperty("TraceId").GetString());
        Assert.Equal("00f067aa0ba902b7", e.GetProperty("SpanId").GetString());
        Assert.Equal("TxnWatch.Monitor.MonitorLog", e.GetProperty("SourceContext").GetString());
        Assert.Equal(JsonValueKind.Number, e.GetProperty("EventId").ValueKind);
    }

    [Fact]
    public void ConsoleOnlyMessageContext_IsNotSentToSplunk()
    {
        var text = Render(GoldenEvent());

        Assert.DoesNotContain("MessageContext", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_HasNoJsonQuotesAroundAGuid()
    {
        using var json = JsonDocument.Parse(Render(GoldenEvent()));
        var message = json.RootElement.GetProperty("event").GetProperty("Message").GetString();

        Assert.Equal($"ALERT STRUCTURING for ****3456 tx {TransactionId}", message);
        Assert.DoesNotContain("\"", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Properties_KeepTheirJsonTypes()
    {
        using var json = JsonDocument.Parse(Render(GoldenEvent()));
        var e = json.RootElement.GetProperty("event");

        Assert.Equal(JsonValueKind.Number, e.GetProperty("Partition").ValueKind);
        Assert.Equal(17, e.GetProperty("Offset").GetInt64());
        Assert.Equal(TransactionId.ToString(), e.GetProperty("TransactionId").GetString());
        Assert.Equal("CAD", e.GetProperty("Amount").GetProperty("Currency").GetString());
        Assert.Equal(9500.50m, e.GetProperty("Amount").GetProperty("Value").GetDecimal());
    }

    [Fact]
    public void ExceptionText_NeverContainsARawAccountId()
    {
        var text = Render(GoldenEvent());
        using var json = JsonDocument.Parse(text);

        var exception = json.RootElement.GetProperty("event").GetProperty("Exception").GetString();
        Assert.Equal("System.InvalidOperationException: Account ****3456 could not be locked", exception);
        Assert.DoesNotContain("ACC-123456", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderedMessage_IsMaskedAgainByTheFormatter_EvenIfTheEnricherDidNotRun()
    {
        var logEvent = Event("Seen {Who}", null, Prop("Who", "ACC-000042 and DEMO-0A1B2C3D4E"));

        using var json = JsonDocument.Parse(Render(logEvent));

        Assert.Equal("Seen ****0042 and ****3D4E", json.RootElement.GetProperty("event").GetProperty("Message").GetString());
    }

    [Fact]
    public void EventWithoutTraceOrException_OmitsThoseFields()
    {
        var logEvent = new LogEvent(At, LogEventLevel.Warning, null, new MessageTemplateParser().Parse("plain"), []);

        using var json = JsonDocument.Parse(Render(logEvent));
        var e = json.RootElement.GetProperty("event");

        Assert.False(e.TryGetProperty("TraceId", out _));
        Assert.False(e.TryGetProperty("SpanId", out _));
        Assert.False(e.TryGetProperty("Exception", out _));
        Assert.False(e.TryGetProperty("EventId", out _));
        Assert.Equal("Warning", e.GetProperty("Level").GetString());
    }

    [Fact]
    public void PlainIntEventId_IsAccepted()
    {
        using var json = JsonDocument.Parse(Render(Event("x", null, Prop("EventId", 77))));

        Assert.Equal(77, json.RootElement.GetProperty("event").GetProperty("EventId").GetInt32());
        Assert.False(json.RootElement.GetProperty("event").TryGetProperty("EventName", out _));
    }
}
