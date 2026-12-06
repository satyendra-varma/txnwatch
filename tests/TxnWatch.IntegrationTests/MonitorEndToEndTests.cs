using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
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

        // --- One TraceId per transaction, from the generator's activity to the monitor's rows ---
        await AssertTraceIdsAsync(run, scenarios, source, ct);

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

        // So the DLQ record leads back to the producer's trace (the monitor logged DeadLettered inside it).
        Assert.True(TraceContext.TryExtract(dead.Message.Headers, out var deadTrace), $"{name}: no valid traceparent in the DLQ record.");
        Assert.Equal(sent.Delivery.TraceId, deadTrace.TraceId.ToHexString());
        Assert.Equal(Header(original, MessageHeaders.DemoScenario), Header(dead, MessageHeaders.DemoScenario));
    }

    /// <summary>
    /// Every stored transaction has the TraceId its message carried on the topic, and every alert has its trigger
    /// transaction's (the last one of the scenario).
    /// </summary>
    private static async Task AssertTraceIdsAsync(
        TestRun run, List<SentBatch> scenarios, List<ConsumeResult<byte[], byte[]>> source, CancellationToken ct)
    {
        var sent = scenarios
            .SelectMany(s => s.Batch.Transactions.Zip(s.Deliveries, (t, d) => (t.TransactionId, d.TraceId, Where: d.Result.TopicPartitionOffset)))
            .ToList();
        Assert.All(sent, s => Assert.Matches("^[0-9a-f]{32}$", s.TraceId));
        Assert.Equal(sent.Count, sent.Select(s => s.TraceId).Distinct(StringComparer.Ordinal).Count()); // a new trace per transaction

        // The TraceId the producer reported is the one in the traceparent header on the topic.
        foreach (var s in sent)
        {
            var record = Assert.Single(source, r => r.TopicPartitionOffset == s.Where);
            Assert.True(TraceContext.TryExtract(record.Message.Headers, out var context));
            Assert.Equal(s.TraceId, context.TraceId.ToHexString());
        }

        await using var db = MonitorHarness.OpenContext(run);
        var stored = await db.Transactions.AsNoTracking().Select(t => new { t.TransactionId, t.TraceId }).ToListAsync(ct);
        var expected = sent.ToDictionary(s => s.TransactionId, s => s.TraceId);
        Assert.Equal(expected.Count, stored.Count);
        Assert.All(stored, t => Assert.Equal(expected[t.TransactionId], t.TraceId));

        var alerts = await db.Alerts.AsNoTracking().Select(a => new { a.TransactionId, a.TraceId }).ToListAsync(ct);
        var triggers = scenarios.Where(s => s.ExpectedRule is not null).ToDictionary(s => s.LastTransactionId, s => s.LastTraceId);
        Assert.Equal(triggers.Count, alerts.Count);
        Assert.All(alerts, a => Assert.Equal(triggers[a.TransactionId], a.TraceId));
    }

    private static string? Header(ConsumeResult<byte[], byte[]> record, string name) => record.Message.Headers.GetLastString(name);
}
