using System.Globalization;
using TxnWatch.Contracts;
using TxnWatch.Domain.Rules;

namespace TxnWatch.Monitor.Report;

/// <summary>
/// The report's arithmetic: inputs in, rows and checks out. No Kafka, no database, so every check is unit-tested
/// against hand-made inputs, including the failures the crash test hunts for.
/// </summary>
internal static class ReportBuilder
{
    private const int MaxListed = 10;

    /// <summary>The AML scenarios in catalog order, with the rule a batch must fire exactly once (null: must fire none).</summary>
    public static IReadOnlyList<(string Scenario, string? ExpectedRule)> Scenarios { get; } =
    [
        (ScenarioNames.LargeCash, RuleIds.LargeCash),
        (ScenarioNames.LargeCashNearMiss, null),
        (ScenarioNames.Structuring, RuleIds.Structuring),
        (ScenarioNames.StructuringNearMiss, null),
        (ScenarioNames.Velocity, RuleIds.Velocity),
        (ScenarioNames.VelocityNearMiss, null),
        (ScenarioNames.HighRiskCountry, RuleIds.HighRiskCountry),
        (ScenarioNames.HighRiskCountryNearMiss, null),
        (ScenarioNames.None, null),
    ];

    public static MonitorReport Build(ReportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var rules = RuleRows(inputs.Alerts);
        var scenarios = ScenarioRows(inputs, out var undetected);
        var deadLetters = DeadLetterRows(inputs);
        var lag = inputs.Partitions.OrderBy(p => p.Partition).ToList();
        var totalLag = lag.Sum(p => p.Lag);

        List<ReportCheck> checks =
        [
            DuplicateCheck(inputs.DuplicateAlertPairs),
            TriggerCheck(scenarios, undetected, totalLag),
            FalsePositiveCheck(scenarios),
            ReconciliationCheck(inputs),
            BrokenMessageCheck(deadLetters, totalLag),
        ];

        return new MonitorReport(inputs, rules, scenarios, deadLetters, lag, checks);
    }

    private static string ScenarioOf(string? header) => string.IsNullOrEmpty(header) ? ScenarioNames.None : header;

    private static List<RuleRow> RuleRows(IReadOnlyList<StoredAlert> alerts)
    {
        var counts = alerts.GroupBy(a => a.RuleId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return RuleIds.All
            .Concat(counts.Keys.Where(k => !RuleIds.All.Contains(k)).Order(StringComparer.Ordinal))
            .Select(r => new RuleRow(r, counts.GetValueOrDefault(r)))
            .ToList();
    }

    private static List<ScenarioRow> ScenarioRows(ReportInputs inputs, out List<string> undetected)
    {
        var sent = inputs.Messages.ToLookup(m => ScenarioOf(m.Scenario), StringComparer.Ordinal);
        var stored = inputs.Transactions.ToLookup(t => ScenarioOf(t.Scenario), StringComparer.Ordinal);
        var alerts = inputs.Alerts.ToLookup(a => ScenarioOf(a.Scenario), StringComparer.Ordinal);

        // Header values seen that are neither AML scenarios nor broken messages: judged like normal traffic.
        var known = Scenarios.Select(s => s.Scenario).Concat(BrokenMessageNames.All).ToHashSet(StringComparer.Ordinal);
        var others = sent.Select(g => g.Key).Concat(stored.Select(g => g.Key)).Concat(alerts.Select(g => g.Key))
            .Where(s => !known.Contains(s))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(s => (Scenario: s, ExpectedRule: (string?)null));

        undetected = [];
        var rows = new List<ScenarioRow>();
        foreach (var (scenario, expectedRule) in Scenarios.Concat(others))
        {
            var batches = sent[scenario].Select(m => m.AccountId ?? "(no key)").Distinct(StringComparer.Ordinal).ToList();
            var scenarioAlerts = alerts[scenario].ToList();
            var detected = 0;
            var unexpected = scenarioAlerts.Count;

            if (expectedRule is not null)
            {
                var byAccount = scenarioAlerts.ToLookup(a => a.AccountId, StringComparer.Ordinal);
                foreach (var account in batches)
                {
                    var batchAlerts = byAccount[account].ToList();
                    if (batchAlerts.Count == 1 && batchAlerts[0].RuleId == expectedRule)
                    {
                        detected++;
                    }
                    else
                    {
                        undetected.Add($"{scenario} {account} ({batchAlerts.Count} alerts)");
                    }
                }

                // One alert of the expected rule per batch is the point; anything beyond that is unexpected.
                var expected = scenarioAlerts.Where(a => a.RuleId == expectedRule).GroupBy(a => a.AccountId, StringComparer.Ordinal).Count();
                unexpected = scenarioAlerts.Count - expected;
            }

            rows.Add(new ScenarioRow(scenario, expectedRule, sent[scenario].Count(), stored[scenario].Count(), batches.Count, detected,
                scenarioAlerts.Count, unexpected));
        }

        return rows;
    }

    private static DeadLetterSummary DeadLetterRows(ReportInputs inputs)
    {
        // A message dead-lettered twice (offsets reset, then replayed) is one message: dedupe by where it came from.
        var distinct = inputs.DeadLetters
            .GroupBy(d => d.OriginalPartition is null || d.OriginalOffset is null ? (object)d : (d.OriginalTopic, d.OriginalPartition, d.OriginalOffset))
            .Select(g => g.Last())
            .ToList();

        var byType = distinct
            .GroupBy(d => d.ErrorType ?? "(no x-dlq-error-type)", StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Count()))
            .ToList();

        var broken = BrokenMessageNames.All.Select(name =>
        {
            var expected = BrokenMessageNames.ExpectedReason(name);
            var letters = distinct.Where(d => d.Scenario == name).ToList();
            return new BrokenRow(name, expected,
                inputs.Messages.Count(m => m.Scenario == name),
                letters.Count,
                letters.Count(d => d.ErrorType == expected));
        }).ToList();

        return new DeadLetterSummary(inputs.DeadLetters.Count, distinct.Count, byType, broken);
    }

    private static ReportCheck DuplicateCheck(int duplicatePairs) => new(
        "No duplicate alerts",
        duplicatePairs == 0,
        Invariant($"(TransactionId, RuleId) pairs with more than one alert: {duplicatePairs}"));

    private static ReportCheck TriggerCheck(List<ScenarioRow> rows, List<string> undetected, long totalLag)
    {
        var triggers = rows.Where(r => r.ExpectedRule is not null).ToList();
        var sent = triggers.Sum(r => r.BatchesSent);
        var detected = triggers.Sum(r => r.BatchesDetected);

        var detail = sent == 0
            ? "no trigger batches on the topic yet"
            : Invariant($"{detected} of {sent} trigger batches have exactly one alert, of their rule");
        if (undetected.Count > 0)
        {
            detail += ". Not: " + List(undetected) + CatchingUp(totalLag);
        }

        return new ReportCheck("Every trigger batch detected exactly once", detected == sent, detail);
    }

    private static ReportCheck FalsePositiveCheck(List<ScenarioRow> rows)
    {
        var offenders = rows.Where(r => r.ExpectedRule is null && r.Alerts > 0).ToList();
        var count = offenders.Sum(r => r.Alerts);
        var detail = Invariant($"alerts on near-miss batches or normal traffic: {count}");
        if (count > 0)
        {
            detail += " (" + string.Join(", ", offenders.Select(r => Invariant($"{r.Scenario} {r.Alerts}"))) + ")";
        }

        return new ReportCheck("No alerts on near-miss or normal traffic", count == 0, detail);
    }

    /// <summary>
    /// The at-least-once invariant itself: the group's committed offset may only cover messages that are safely
    /// written, in PostgreSQL (by source position, or by TransactionId if it arrived twice) or in the DLQ.
    /// </summary>
    private static ReportCheck ReconciliationCheck(ReportInputs inputs)
    {
        var committed = inputs.Partitions.Where(p => p.Committed is not null).ToDictionary(p => p.Partition, p => p.Committed!.Value);
        var storedAt = inputs.Transactions.Select(t => (t.SourcePartition, t.SourceOffset)).ToHashSet();
        var storedIds = inputs.Transactions.Select(t => t.TransactionId).ToHashSet();
        var deadLettered = inputs.DeadLetters
            .Where(d => d.OriginalTopic == inputs.Topic && d.OriginalPartition is not null && d.OriginalOffset is not null)
            .Select(d => (d.OriginalPartition!.Value, d.OriginalOffset!.Value))
            .ToHashSet();

        var covered = inputs.Messages.Where(m => committed.TryGetValue(m.Partition, out var c) && m.Offset < c).ToList();
        var missing = covered
            .Where(m => !storedAt.Contains((m.Partition, m.Offset))
                && !(m.TransactionId is { } id && storedIds.Contains(id))
                && !deadLettered.Contains((m.Partition, m.Offset)))
            .Select(m => Invariant($"p{m.Partition}@{m.Offset}"))
            .ToList();

        var detail = committed.Count == 0
            ? Invariant($"group {inputs.GroupId} has no committed offsets on {inputs.Topic} yet")
            : missing.Count == 0
                ? Invariant($"all {covered.Count} messages below the committed offsets are in PostgreSQL or the DLQ")
                : Invariant($"{missing.Count} of {covered.Count} messages below the committed offsets are in neither PostgreSQL nor the DLQ: {List(missing)}");

        return new ReportCheck("Committed offsets never ran ahead of the writes", missing.Count == 0, detail);
    }

    private static ReportCheck BrokenMessageCheck(DeadLetterSummary deadLetters, long totalLag)
    {
        var sent = deadLetters.Broken.Where(b => b.Sent > 0).ToList();
        var wrong = sent.Where(b => b.DeadLettered < b.Sent || b.WithExpectedReason < b.DeadLettered).ToList();

        var detail = sent.Count == 0
            ? "no broken messages on the topic"
            : Invariant($"{sent.Sum(b => b.WithExpectedReason)} of {sent.Sum(b => b.Sent)} broken messages are in the DLQ with their expected reason");
        if (wrong.Count > 0)
        {
            detail += ". Not: " + string.Join(", ", wrong.Select(b => b.Name)) + CatchingUp(totalLag);
        }

        return new ReportCheck("Broken messages dead-lettered with the expected reason", wrong.Count == 0, detail);
    }

    private static string CatchingUp(long totalLag) =>
        totalLag > 0 ? Invariant($" (lag {totalLag}: the monitor may still be catching up; run the report again)") : string.Empty;

    private static string List(List<string> items) =>
        string.Join(", ", items.Take(MaxListed)) + (items.Count > MaxListed ? Invariant($" and {items.Count - MaxListed} more") : string.Empty);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
