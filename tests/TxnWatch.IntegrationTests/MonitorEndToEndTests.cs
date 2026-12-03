using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Report;
using Xunit;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// The whole monitor against a real broker and a real PostgreSQL, fed by the generator's own demo code path.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MonitorEndToEndTests(InfrastructureFixture infrastructure)
{
    private static readonly string[] HighRisk = ["KP", "IR", "MM"];

    [Fact]
    public async Task DemoAllAndBrokenMessages_FourExactAlerts_EachBrokenMessageDeadLetteredOnce_ReportPasses()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, infrastructure.SharedPostgres, queryTimeoutSeconds: 15, ct);
        var kafka = new KafkaProbe(run.BootstrapServers);

        await using var monitor = MonitorHarness.Create(run);
        await monitor.StartAsync(ct);

        // --- What "demo all" and "demo broken" send ---
        using var traffic = new DemoTraffic(run.BootstrapServers, run.Topic, HighRisk);
        var scenarios = await traffic.SendAllScenariosAsync();
        var broken = await traffic.SendBrokenMessagesAsync();
        var transactionCount = scenarios.Sum(s => s.Batch.Transactions.Count);

        await Wait.UntilAsync(
            $"the monitor to process {transactionCount} transactions and dead-letter {broken.Count} broken messages",
            () => Task.FromResult(monitor.Stats.Snapshot()),
            s => s.Processed == transactionCount && s.DeadLettered == broken.Count,
            s => s.ToString(),
            monitor.Logs.Recent,
            cancellationToken: ct);

        // Graceful stop commits the offsets, which is what the report's lag check reads.
        await monitor.StopAsync(ct);

        // --- Alerts: exactly the four triggers, each on the last transaction of its batch ---
        var db = await DbState.ReadAsync(run, ct);
        var expected = scenarios
            .Where(s => s.ExpectedRule is not null)
            .Select(s => (s.LastTransactionId, Rule: s.ExpectedRule!))
            .OrderBy(e => e.LastTransactionId)
            .ToList();
        Assert.Equal(4, expected.Count);
        Assert.Equal(
            expected,
            db.Alerts.Select(a => (a.TransactionId, a.RuleId)).OrderBy(a => a.TransactionId).ToList());
        Assert.Equal(0, db.DuplicateAlertPairs);

        var nearMissAccounts = scenarios.Where(s => s.ExpectedRule is null).Select(s => s.Batch.AccountId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(db.Alerts, a => nearMissAccounts.Contains(a.AccountId));

        // Broken messages never became transactions.
        Assert.Equal(transactionCount, db.TransactionIds.Count);
        Assert.DoesNotContain(broken, b => db.TransactionIds.Contains(b.Message.TransactionId));

        var totals = monitor.Stats.Snapshot();
        Assert.Equal(4, totals.AlertsRaised);
        Assert.Equal(0, totals.Redelivered);

        // --- Dead letters: each broken message once, with every header and its original bytes ---
        var deadLetters = kafka.ReadAll(run.DeadLetterTopic);
        Assert.Equal(broken.Count, deadLetters.Count);

        var source = kafka.ReadAll(run.Topic);
        foreach (var sent in broken)
        {
            AssertDeadLettered(sent, run, deadLetters, source);
        }

        // --- The report agrees ---
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var reportSource = new ReportDataSource(Options.Create(monitor.Settings), monitor.Db);
        var exitCode = await new ReportCommand(reportSource, TimeProvider.System, output).RunAsync(ct);
        Assert.True(exitCode == ReportCommand.AllChecksPassed, $"report exit code {exitCode}:{Environment.NewLine}{output}");
    }

    private static void AssertDeadLettered(
        SentBroken sent, TestRun run, List<ConsumeResult<byte[], byte[]>> deadLetters, List<ConsumeResult<byte[], byte[]>> source)
    {
        var name = sent.Name;
        var where = sent.Result.TopicPartitionOffset;

        var matches = deadLetters
            .Where(d => Header(d, DeadLetterHeaders.OriginalOffset) == where.Offset.Value.ToString(CultureInfo.InvariantCulture)
                && Header(d, DeadLetterHeaders.OriginalPartition) == where.Partition.Value.ToString(CultureInfo.InvariantCulture))
            .ToList();
        var dead = Assert.Single(matches);

        // All nine x-dlq-* headers are present, and they say what happened.
        foreach (var header in DeadLetterHeaders.All)
        {
            Assert.True(dead.Message.Headers.TryGetLastBytes(header, out _), $"{name}: header {header} missing.");
        }

        Assert.Equal(BrokenMessageNames.ExpectedReason(name), Header(dead, DeadLetterHeaders.ErrorType));
        Assert.Equal(run.Topic, Header(dead, DeadLetterHeaders.OriginalTopic));
        Assert.Equal(run.GroupId, Header(dead, DeadLetterHeaders.ConsumerGroup));
        Assert.Equal(name == BrokenMessageNames.BrokenOverflow ? "3" : "1", Header(dead, DeadLetterHeaders.Attempts));
        Assert.False(string.IsNullOrWhiteSpace(Header(dead, DeadLetterHeaders.ErrorMessage)), $"{name}: empty error message.");
        Assert.True(
            DateTimeOffset.TryParse(Header(dead, DeadLetterHeaders.FailedAt), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            $"{name}: x-dlq-failed-at is not a date: {Header(dead, DeadLetterHeaders.FailedAt)}");

        // The original, byte for byte: key, value and the producer's headers. Compared with what is in the source topic.
        var original = Assert.Single(source, s => s.TopicPartitionOffset == where);
        Assert.Equal(Encoding.UTF8.GetBytes(sent.Message.AccountId), dead.Message.Key);
        Assert.Equal(original.Message.Key, dead.Message.Key);
        Assert.Equal(sent.Message.Body, dead.Message.Value);
        Assert.Equal(original.Message.Value, dead.Message.Value);
        Assert.Equal(name, Header(dead, MessageHeaders.DemoScenario));
        Assert.Equal(Header(original, MessageHeaders.TraceParent), Header(dead, MessageHeaders.TraceParent));
        Assert.NotNull(Header(dead, MessageHeaders.TraceParent));
        Assert.Equal(Header(original, MessageHeaders.DemoScenario), Header(dead, MessageHeaders.DemoScenario));
    }

    private static string? Header(ConsumeResult<byte[], byte[]> record, string name) => record.Message.Headers.GetLastString(name);
}
