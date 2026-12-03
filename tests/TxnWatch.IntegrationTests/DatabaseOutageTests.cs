using System.Globalization;
using Microsoft.Extensions.Options;
using TxnWatch.Monitor.Report;
using Xunit;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// PostgreSQL goes away while messages keep arriving. A broken environment is not a bad message: the monitor must
/// pause, keep the message, never dead-letter, never advance its offsets, and catch up when the database returns.
/// <para>
/// Pausing a container freezes everything in it, so this test starts its own PostgreSQL container instead of using the
/// shared one: no other test can be running against a database that is frozen. (Kafka stays shared; it is never touched.)
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseOutageTests(InfrastructureFixture infrastructure)
{
    private static readonly string[] HighRisk = ["KP", "IR", "MM"];

    [Fact]
    public async Task PostgresPaused_MonitorPausesWithoutDeadLetteringOrCommitting_ThenCatchesUpExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        // 2 s connect and command timeouts: each Polly try fails fast while the container is frozen.
        await using var postgres = await StartPostgresAsync(ct);
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, postgres, queryTimeoutSeconds: 2, ct);
        var kafka = new KafkaProbe(run.BootstrapServers);

        await using var monitor = MonitorHarness.Create(run);
        await monitor.StartAsync(ct);
        using var traffic = new DemoTraffic(run.BootstrapServers, run.Topic, HighRisk);

        // --- Caught up: batch 1 processed, and its offsets committed (auto-commit runs every 5 s) ---
        var batch1 = await traffic.SendAllScenariosAsync();
        var count1 = batch1.Sum(s => s.Batch.Transactions.Count);
        await Wait.UntilAsync(
            $"batch 1 ({count1} transactions) to be processed and its offsets committed",
            async () => (monitor.Stats.Snapshot(), (await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions)).Values.Sum()),
            o => o.Item1.Processed == count1 && o.Item2 == count1,
            o => $"{o.Item1}, committed offsets total {o.Item2}",
            monitor.Logs.Recent,
            cancellationToken: ct);
        var committedBefore = await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions);

        // --- The database freezes; more traffic arrives ---
        await postgres.PauseAsync(ct);
        var batch2 = await traffic.SendAllScenariosAsync();
        var count2 = batch2.Sum(s => s.Batch.Transactions.Count);

        try
        {
            await Wait.UntilAsync(
                "the monitor to report it is paused (database outage)",
                () => Task.FromResult(monitor.Stats.Snapshot()),
                s => s.Paused,
                s => s.ToString(),
                monitor.Logs.Recent,
                cancellationToken: ct);

            // Hold for longer than the 5 s auto-commit interval, so "offsets didn't advance" means something.
            await Wait.HoldsForAsync(
                "the monitor to stay paused, dead-letter nothing and commit nothing",
                async () =>
                {
                    var stats = monitor.Stats.Snapshot();
                    if (!stats.Paused)
                    {
                        return $"monitor resumed: {stats}";
                    }

                    if (stats.DeadLettered != 0)
                    {
                        return $"dead-lettered {stats.DeadLettered} message(s) during the outage";
                    }

                    var dlq = kafka.HighWatermarks(run.DeadLetterTopic).Values.Sum();
                    if (dlq != 0)
                    {
                        return $"{dlq} record(s) in the dead-letter topic";
                    }

                    var committed = await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions);
                    return committed.OrderBy(c => c.Key).SequenceEqual(committedBefore.OrderBy(c => c.Key))
                        ? null
                        : $"committed offsets moved from {Show(committedBefore)} to {Show(committed)}";
                },
                TimeSpan.FromSeconds(12),
                ct);
        }
        finally
        {
            // Never leave a frozen container behind, whatever the assertions above did.
            await postgres.UnpauseAsync(CancellationToken.None);
        }

        // --- The database is back: the monitor catches up with everything, once ---
        var total = count1 + count2;
        var highs = kafka.HighWatermarks(run.Topic);
        await Wait.UntilAsync(
            $"all {total} transactions stored, monitor resumed and every offset committed",
            async () =>
            {
                var db = await DbState.ReadAsync(run, ct);
                var committed = await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions);
                return (db.TransactionIds.Count, monitor.Stats.Snapshot().Paused, Committed: committed.Values.Sum());
            },
            o => o.Count == total && !o.Paused && o.Committed == highs.Values.Sum(),
            o => $"{o.Count} transactions stored, paused={o.Paused}, committed total {o.Committed} of {highs.Values.Sum()}",
            monitor.Logs.Recent,
            cancellationToken: ct);

        await monitor.StopAsync(ct);

        var state = await DbState.ReadAsync(run, ct);
        Assert.Equal(total, state.TransactionIds.Count);
        Assert.Equal(total, state.TransactionIds.Distinct().Count());
        Assert.Equal(0, state.DuplicateAlertPairs);

        var expected = batch1.Concat(batch2)
            .Where(s => s.ExpectedRule is not null)
            .Select(s => (s.LastTransactionId, Rule: s.ExpectedRule!))
            .OrderBy(e => e.LastTransactionId)
            .ToList();
        Assert.Equal(8, expected.Count);
        Assert.Equal(expected, state.Alerts.Select(a => (a.TransactionId, a.RuleId)).OrderBy(a => a.TransactionId).ToList());

        Assert.Equal(0, kafka.HighWatermarks(run.DeadLetterTopic).Values.Sum());
        Assert.Equal(0, monitor.Stats.Snapshot().DeadLettered);
        Assert.False(monitor.Stats.Snapshot().Paused);

        var output = new StringWriter(CultureInfo.InvariantCulture);
        var reportSource = new ReportDataSource(Options.Create(monitor.Settings), monitor.Db);
        var exitCode = await new ReportCommand(reportSource, TimeProvider.System, output).RunAsync(ct);
        Assert.True(exitCode == ReportCommand.AllChecksPassed, $"report exit code {exitCode}:{Environment.NewLine}{output}");
    }

    private static Task<Testcontainers.PostgreSql.PostgreSqlContainer> StartPostgresAsync(CancellationToken cancellationToken) =>
        InfrastructureFixture.StartPrivatePostgresAsync(cancellationToken);

    private static string Show(Dictionary<int, long> offsets) =>
        string.Join(", ", offsets.OrderBy(o => o.Key).Select(o => string.Create(CultureInfo.InvariantCulture, $"p{o.Key}@{o.Value}")));
}
