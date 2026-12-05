using Microsoft.EntityFrameworkCore;
using TxnWatch.Domain;
using TxnWatch.Monitor.Processing;
using Xunit;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// Kafka delivers at least once, so the monitor must be safe to replay: the transaction row is the inbox, and a
/// message that was already committed is recognised and skipped.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReplayTests(InfrastructureFixture infrastructure)
{
    private static readonly string[] HighRisk = ["KP", "IR", "MM"];

    [Fact]
    public async Task ResetOffsetsToEarliest_SecondRunRedeliversEverything_StoresNothingNew()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, infrastructure.SharedPostgres, queryTimeoutSeconds: 15, ct);
        var kafka = new KafkaProbe(run.BootstrapServers);

        // --- Run 1: process the 8 scenarios, then stop gracefully (commit + leave the group) ---
        DbState first;
        int messageCount;
        await using (var monitor = MonitorHarness.Create(run))
        {
            await monitor.StartAsync(ct);
            using var traffic = new DemoTraffic(run.BootstrapServers, run.Topic, HighRisk);
            var scenarios = await traffic.SendAllScenariosAsync();
            messageCount = scenarios.Sum(s => s.Batch.Transactions.Count);

            await Wait.UntilAsync(
                $"run 1 to process all {messageCount} messages",
                () => Task.FromResult(monitor.Stats.Snapshot()),
                s => s.Processed == messageCount,
                s => s.ToString(),
                monitor.Logs.Recent,
                cancellationToken: ct);

            await monitor.StopAsync(ct);
            Assert.Equal(0, monitor.Stats.Snapshot().Redelivered);
            first = await DbState.ReadAsync(run, ct);
        }

        Assert.Equal(messageCount, first.TransactionIds.Count);
        Assert.Equal(4, first.Alerts.Count);

        // The group committed everything it read...
        Assert.Equal(
            kafka.HighWatermarks(run.Topic).Values.Sum(),
            (await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions)).Values.Sum());

        // --- Rewind the group to the start (it must be empty first: ResetToEarliestAsync waits for that) ---
        await kafka.ResetToEarliestAsync(run.GroupId, run.Topic, TestRun.SourcePartitions, TimeSpan.FromSeconds(60));
        Assert.All(
            await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions),
            p => Assert.Equal(0, p.Value));

        // --- Run 2: same group, same database. Every message comes again and is recognised ---
        await using (var monitor = MonitorHarness.Create(run))
        {
            await monitor.StartAsync(ct);

            var seen = await Wait.UntilAsync(
                $"run 2 to be redelivered all {messageCount} messages",
                () => Task.FromResult(monitor.Stats.Snapshot()),
                s => s.Redelivered >= messageCount,
                s => s.ToString(),
                monitor.Logs.Recent,
                cancellationToken: ct);
            await monitor.StopAsync(ct);

            var totals = monitor.Stats.Snapshot();
            Assert.Equal(messageCount, totals.Redelivered);
            Assert.Equal(0, totals.Processed);
            Assert.Equal(0, totals.AlertsRaised);
            Assert.Equal(0, totals.DeadLettered);
            Assert.Equal(seen.Redelivered, totals.Redelivered);
        }

        // Same rows, same alerts, same alert ids: nothing was rewritten.
        var second = await DbState.ReadAsync(run, ct);
        Assert.Equal(first.TransactionIds, second.TransactionIds);
        Assert.Equal(first.Alerts, second.Alerts);
        Assert.Equal(0, second.DuplicateAlertPairs);
    }

    [Fact]
    public async Task ProcessSameTransactionTwice_ProcessedThenAlreadyProcessed_OneRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, infrastructure.SharedPostgres, queryTimeoutSeconds: 15, ct);
        await using var monitor = MonitorHarness.Create(run, runConsumer: false);
        await monitor.StartAsync(ct);
        var processor = monitor.Services.GetService(typeof(TransactionProcessor)) as TransactionProcessor ?? throw new InvalidOperationException("TransactionProcessor not registered.");

        var transaction = NewTransaction(Guid.CreateVersion7(), 50.00m);
        var source = new MessageSource(0, 0, null);

        var first = await processor.ProcessAsync(transaction, source, ct);
        var second = await processor.ProcessAsync(transaction, new MessageSource(0, 0, null), ct);

        Assert.Equal(ProcessOutcome.Processed, first.Outcome);
        Assert.Equal(ProcessOutcome.AlreadyProcessed, second.Outcome);
        Assert.Empty(second.Alerts);

        await using var db = MonitorHarness.OpenContext(run);
        Assert.Equal(1, await db.Transactions.CountAsync(t => t.TransactionId == transaction.TransactionId, ct));
        Assert.Equal(1, await db.Transactions.CountAsync(ct));
    }

    [Fact]
    public async Task ProcessSameTransactionIdWithDifferentAmount_Conflict_StoredRowUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, infrastructure.SharedPostgres, queryTimeoutSeconds: 15, ct);
        await using var monitor = MonitorHarness.Create(run, runConsumer: false);
        await monitor.StartAsync(ct);
        var processor = monitor.Services.GetService(typeof(TransactionProcessor)) as TransactionProcessor ?? throw new InvalidOperationException("TransactionProcessor not registered.");

        var id = Guid.CreateVersion7();
        var source = new MessageSource(0, 0, null);

        var original = await processor.ProcessAsync(NewTransaction(id, 50.00m), source, ct);
        var conflicting = await processor.ProcessAsync(NewTransaction(id, 75.00m), new MessageSource(0, 1, null), ct);

        Assert.Equal(ProcessOutcome.Processed, original.Outcome);
        Assert.Equal(ProcessOutcome.Conflict, conflicting.Outcome);
        Assert.Contains(nameof(Transaction.Amount), conflicting.ConflictReason, StringComparison.Ordinal);

        await using var db = MonitorHarness.OpenContext(run);
        var stored = await db.Transactions.AsNoTracking().SingleAsync(t => t.TransactionId == id, ct);
        Assert.Equal(50.00m, stored.Amount);
        Assert.Equal(0, stored.SourcePartition);
        Assert.Equal(0, stored.SourceOffset);
    }

    private static Transaction NewTransaction(Guid id, decimal amount) => new(
        id,
        "TEST-ACCOUNT",
        new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        amount,
        "CAD",
        TransactionType.CardPayment,
        Channel.Online,
        "CA");
}
