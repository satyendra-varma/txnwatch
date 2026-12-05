using System.Globalization;
using TxnWatch.Contracts;

namespace TxnWatch.Monitor.Report;

/// <summary>Plain-text rendering of a <see cref="MonitorReport"/>. Invariant culture, fixed-width columns.</summary>
internal static class ReportPrinter
{
    public static void Print(MonitorReport report, TextWriter output, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(output);

        var i = report.Inputs;
        Line(output, $"TxnWatch report: group {i.GroupId} on {i.Topic}, {generatedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z");
        Line(output, $"Read {i.Messages.Count} messages from {i.Topic}, {i.DeadLetters.Count} from {i.DeadLetterTopic}, {i.Transactions.Count} transactions and {i.Alerts.Count} alerts from PostgreSQL");

        output.WriteLine();
        output.WriteLine("Alerts by rule");
        foreach (var rule in report.Rules)
        {
            Line(output, $"  {rule.RuleId,-28} {rule.Alerts,7}");
        }

        output.WriteLine();
        Line(output, $"  {"Scenario",-28} {"Expected",-18} {"Sent",7} {"Stored",7} {"Batches",8} {"Detected",9} {"Alerts",7} {"Unexpected",11}");
        foreach (var row in report.Scenarios)
        {
            var normal = row.Scenario == ScenarioNames.None;
            var name = normal ? "normal traffic (none)" : row.Scenario;
            var expected = row.ExpectedRule ?? "no alert";
            var batches = normal ? "-" : row.BatchesSent.ToString(CultureInfo.InvariantCulture);
            var detected = row.ExpectedRule is null ? "-" : row.BatchesDetected.ToString(CultureInfo.InvariantCulture);
            Line(output, $"  {name,-28} {expected,-18} {row.MessagesSent,7} {row.MessagesStored,7} {batches,8} {detected,9} {row.Alerts,7} {row.UnexpectedAlerts,11}");
        }

        output.WriteLine();
        var dlq = report.DeadLetters;
        Line(output, $"Dead-letter queue {i.DeadLetterTopic}: {dlq.Records} records, {dlq.DistinctMessages} distinct messages (a replay dead-letters a message again)");
        foreach (var (errorType, count) in dlq.ByErrorType)
        {
            Line(output, $"  {errorType,-28} {count,7}");
        }

        Line(output, $"  {"Broken-message demo",-28} {"Expected reason",-26} {"Sent",5} {"In DLQ",7} {"As expected",12}");
        foreach (var b in dlq.Broken)
        {
            Line(output, $"  {b.Name,-28} {b.ExpectedReason,-26} {b.Sent,5} {b.DeadLettered,7} {b.WithExpectedReason,12}");
        }

        output.WriteLine();
        Line(output, $"Consumer lag ({i.GroupId} on {i.Topic})");
        foreach (var p in report.Lag)
        {
            var committed = p.Committed?.ToString(CultureInfo.InvariantCulture) ?? "none";
            Line(output, $"  p{p.Partition}  committed {committed,8}  end {p.HighWatermark,8}  lag {p.Lag,6}");
        }

        if (report.TotalLag > 0)
        {
            Line(output, $"  Total lag {report.TotalLag}: still catching up, or not running. Run the report again once the lag is 0.");
        }

        output.WriteLine();
        output.WriteLine("Checks");
        foreach (var check in report.Checks)
        {
            Line(output, $"  {(check.Passed ? "PASS" : "FAIL")}  {check.Name}: {check.Detail}");
        }

        output.WriteLine();
        output.WriteLine(report.AllPassed ? "All checks passed." : "Some checks FAILED.");
    }

    private static void Line(TextWriter output, FormattableString text) => output.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
