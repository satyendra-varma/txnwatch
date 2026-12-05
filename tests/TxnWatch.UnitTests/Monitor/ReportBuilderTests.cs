using TxnWatch.Contracts;
using TxnWatch.Domain.Rules;
using TxnWatch.Monitor.Report;
using TxnWatch.UnitTests.Scenarios;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>
/// The report's checks against hand-made inputs, including the failures the crash test is designed to catch:
/// a skipped message, a duplicate alert, a missed or doubled detection.
/// </summary>
public class ReportBuilderTests
{
    private const string Topic = "transactions";

    /// <summary>A small, healthy world: one large-cash batch, one near-miss, normal traffic, one broken message.</summary>
    private sealed class World
    {
        public List<SourceMessage> Messages { get; } = [];

        public List<DeadLetterRecord> DeadLetters { get; } = [];

        public List<StoredTransaction> Transactions { get; } = [];

        public List<StoredAlert> Alerts { get; } = [];

        public Dictionary<int, long?> Committed { get; } = new() { [0] = null };

        public int DuplicatePairs { get; set; }

        /// <summary>Sends a message on partition 0 and, unless told otherwise, stores it as processed.</summary>
        public Guid Send(string account, string? scenario, bool store = true)
        {
            var id = Guid.CreateVersion7();
            var offset = Messages.Count;
            Messages.Add(new SourceMessage(0, offset, account, scenario, id));
            if (store)
            {
                Transactions.Add(new StoredTransaction(id, account, scenario, 0, offset));
            }

            Committed[0] = Messages.Count;
            return id;
        }

        public void Alert(Guid transactionId, string account, string rule, string? scenario) =>
            Alerts.Add(new StoredAlert(transactionId, account, rule, scenario));

        public void SendBroken(string name, string? errorType = null)
        {
            var offset = Messages.Count;
            Messages.Add(new SourceMessage(0, offset, "DEMO-BROKEN", name, null));
            DeadLetters.Add(new DeadLetterRecord(errorType ?? BrokenMessageNames.ExpectedReason(name), Topic, 0, offset, name));
            Committed[0] = Messages.Count;
        }

        public MonitorReport Build(long highWatermarkExtra = 0) => ReportBuilder.Build(new ReportInputs(
            Topic, "transactions.dlq", "aml-monitor", Messages, DeadLetters, Transactions, Alerts, DuplicatePairs,
            Committed.Select(c => new PartitionPosition(c.Key, 0, Messages.Count + highWatermarkExtra, c.Value)).ToList()));

        public static World Healthy()
        {
            var w = new World();
            w.Send("ACC-000001", ScenarioNames.None);
            var trigger = w.Send("DEMO-LC", ScenarioNames.LargeCash);
            w.Alert(trigger, "DEMO-LC", RuleIds.LargeCash, ScenarioNames.LargeCash);
            w.Send("DEMO-LCN", ScenarioNames.LargeCashNearMiss);
            w.SendBroken(BrokenMessageNames.BrokenAmount);
            return w;
        }
    }

    private static ReportCheck Check(MonitorReport report, string startsWith) =>
        Assert.Single(report.Checks, c => c.Name.StartsWith(startsWith, StringComparison.Ordinal));

    [Fact]
    public void Healthy_AllChecksPass()
    {
        var report = World.Healthy().Build();

        Assert.All(report.Checks, c => Assert.True(c.Passed, c.Name + ": " + c.Detail));
        Assert.True(report.AllPassed);
        Assert.Equal(5, report.Checks.Count);
    }

    [Fact]
    public void Healthy_RowsCountWhatWasSentStoredAndDetected()
    {
        var report = World.Healthy().Build();

        var largeCash = Assert.Single(report.Scenarios, r => r.Scenario == ScenarioNames.LargeCash);
        Assert.Equal(new ScenarioRow(ScenarioNames.LargeCash, RuleIds.LargeCash, 1, 1, 1, 1, 1, 0), largeCash);
        Assert.Equal(1, Assert.Single(report.Rules, r => r.RuleId == RuleIds.LargeCash).Alerts);
        Assert.Equal(0, Assert.Single(report.Rules, r => r.RuleId == RuleIds.Velocity).Alerts);
        Assert.Equal(1, Assert.Single(report.DeadLetters.Broken, b => b.Name == BrokenMessageNames.BrokenAmount).WithExpectedReason);
    }

    [Fact]
    public void DuplicateAlertPairs_FailTheDuplicateCheck()
    {
        var w = World.Healthy();
        w.DuplicatePairs = 1;

        Assert.False(Check(w.Build(), "No duplicate alerts").Passed);
    }

    [Fact]
    public void TriggerBatchWithoutAlert_FailsAndIsNamed()
    {
        var w = World.Healthy();
        w.Send("DEMO-VEL", ScenarioNames.Velocity);

        var check = Check(w.Build(), "Every trigger batch");

        Assert.False(check.Passed);
        Assert.Contains("DEMO-VEL", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TriggerBatchAlertedTwice_FailsAndCountsTheExtraAsUnexpected()
    {
        var w = World.Healthy();
        var second = w.Send("DEMO-LC", ScenarioNames.LargeCash);
        w.Alert(second, "DEMO-LC", RuleIds.LargeCash, ScenarioNames.LargeCash);

        var report = w.Build();

        Assert.False(Check(report, "Every trigger batch").Passed);
        Assert.Equal(1, Assert.Single(report.Scenarios, r => r.Scenario == ScenarioNames.LargeCash).UnexpectedAlerts);
    }

    [Fact]
    public void TriggerBatchAlertedByTheWrongRule_Fails()
    {
        var w = new World();
        var id = w.Send("DEMO-HRC", ScenarioNames.HighRiskCountry);
        w.Alert(id, "DEMO-HRC", RuleIds.LargeCash, ScenarioNames.HighRiskCountry);

        var report = w.Build();

        Assert.False(Check(report, "Every trigger batch").Passed);
        Assert.Equal(1, Assert.Single(report.Scenarios, r => r.Scenario == ScenarioNames.HighRiskCountry).UnexpectedAlerts);
    }

    [Theory]
    [InlineData(ScenarioNames.LargeCashNearMiss)]
    [InlineData(ScenarioNames.None)]
    [InlineData(null)]
    [InlineData("some-unknown-header")]
    public void AlertOnNearMissOrNormalTraffic_FailsTheFalsePositiveCheck(string? scenario)
    {
        var w = World.Healthy();
        var id = w.Send("ACC-000777", scenario);
        w.Alert(id, "ACC-000777", RuleIds.Velocity, scenario);

        Assert.False(Check(w.Build(), "No alerts on near-miss").Passed);
    }

    [Fact]
    public void CommittedMessageMissingEverywhere_FailsReconciliationWithItsPosition()
    {
        // The bug the crash test hunts: the offset was committed, the write never happened.
        var w = World.Healthy();
        w.Send("ACC-000002", ScenarioNames.None, store: false);

        var check = Check(w.Build(), "Committed offsets never ran ahead");

        Assert.False(check.Passed);
        Assert.Contains("p0@4", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void UnstoredMessageAboveTheCommittedOffset_IsNotAFailure()
    {
        // Not committed yet: the monitor still owes it, which is lag, not loss.
        var w = World.Healthy();
        var committed = w.Committed[0];
        w.Send("ACC-000002", ScenarioNames.None, store: false);
        w.Committed[0] = committed;

        var report = w.Build();

        Assert.True(Check(report, "Committed offsets never ran ahead").Passed);
        Assert.Equal(1, report.TotalLag);
    }

    [Fact]
    public void MessageStoredUnderAnotherOffset_CountsAsWritten()
    {
        // The same transaction produced twice: the second copy was recognised by TransactionId, not position.
        var w = World.Healthy();
        var id = w.Send("ACC-000003", ScenarioNames.None);
        w.Messages.Add(new SourceMessage(0, w.Messages.Count, "ACC-000003", ScenarioNames.None, id));
        w.Committed[0] = w.Messages.Count;

        Assert.True(Check(w.Build(), "Committed offsets never ran ahead").Passed);
    }

    [Fact]
    public void NoCommittedOffsets_ReconciliationPassesAndSaysSo()
    {
        var w = World.Healthy();
        w.Committed[0] = null;

        var check = Check(w.Build(), "Committed offsets never ran ahead");

        Assert.True(check.Passed);
        Assert.Contains("no committed offsets", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void DeadLetteredTwiceAfterAReplay_IsOneDistinctMessage()
    {
        var w = World.Healthy();
        w.DeadLetters.Add(w.DeadLetters[0]);

        var report = w.Build();

        Assert.Equal(2, report.DeadLetters.Records);
        Assert.Equal(1, report.DeadLetters.DistinctMessages);
        Assert.True(Check(report, "Broken messages").Passed);
    }

    [Fact]
    public void BrokenMessageWithTheWrongReason_FailsTheBrokenCheck()
    {
        var w = World.Healthy();
        w.SendBroken(BrokenMessageNames.BrokenOverflow, DeadLetterReasons.ValidationFailed);

        var check = Check(w.Build(), "Broken messages");

        Assert.False(check.Passed);
        Assert.Contains(BrokenMessageNames.BrokenOverflow, check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void BrokenMessageNotYetDeadLettered_FailsAndMentionsTheLag()
    {
        var w = World.Healthy();
        w.Messages.Add(new SourceMessage(0, w.Messages.Count, "DEMO-B", BrokenMessageNames.BrokenJson, null));

        var check = Check(w.Build(), "Broken messages");

        Assert.False(check.Passed);
        Assert.Contains("catching up", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Lag_IsHighWatermarkMinusCommitted_OrEverythingWhenNeverCommitted()
    {
        Assert.Equal(5, new PartitionPosition(0, 10, 20, 15).Lag);
        Assert.Equal(10, new PartitionPosition(0, 10, 20, null).Lag);
    }

    [Fact]
    public void Scenarios_CoverEveryScenarioNameWithItsRule()
    {
        var names = typeof(ScenarioNames).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);

        Assert.Equal(names.Order(StringComparer.Ordinal), ReportBuilder.Scenarios.Select(s => s.Scenario).Order(StringComparer.Ordinal));
        foreach (var (scenario, rule) in ReportBuilder.Scenarios)
        {
            Assert.Equal(ScenarioTestData.ExpectedRule(scenario), rule);
        }
    }

    [Fact]
    public void Printer_WritesEveryCheckAndTheVerdict()
    {
        var report = World.Healthy().Build();
        using var output = new StringWriter();

        ReportPrinter.Print(report, output, new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

        var text = output.ToString();
        foreach (var check in report.Checks)
        {
            Assert.Contains("PASS  " + check.Name, text, StringComparison.Ordinal);
        }

        Assert.Contains("All checks passed.", text, StringComparison.Ordinal);
        Assert.Contains("normal traffic (none)", text, StringComparison.Ordinal);
    }
}
