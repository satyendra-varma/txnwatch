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

    /// <summary>
    /// The rebalance paths of outage mode. Two monitors share the partitions; the database freezes; one monitor leaves
    /// (Ctrl+C) while the other is paused. The partitions that move must stay paused on their new owner (not processed,
    /// not dead-lettered, nothing committed) until the database returns, and then be processed from the leaver's
    /// committed offsets: every transaction once, the same alerts as without the outage.
    /// </summary>
    [Fact]
    public async Task PartitionsMoveDuringAnOutage_NewOwnerKeepsThemPaused_ThenEverythingIsProcessedOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var postgres = await StartPostgresAsync(ct);
        var run = await TestRun.CreateAsync(infrastructure.BootstrapServers, postgres, queryTimeoutSeconds: 2, ct);
        var kafka = new KafkaProbe(run.BootstrapServers);

        await using var one = MonitorHarness.Create(run);
        await using var two = MonitorHarness.Create(run);
        await one.StartAsync(ct);
        await two.StartAsync(ct);
        string Logs() => $"monitor 1:{Environment.NewLine}{one.Logs.Recent()}{Environment.NewLine}monitor 2:{Environment.NewLine}{two.Logs.Recent()}";

        // --- Two members; the broker splits the 3 partitions between them ---
        await Wait.UntilAsync(
            "both monitors to own partitions",
            () => Task.FromResult((One: Owned(one), Two: Owned(two))),
            o => o.One.Count > 0 && o.Two.Count > 0 && o.One.Concat(o.Two).Distinct().Count() == TestRun.SourcePartitions && o.One.Count + o.Two.Count == TestRun.SourcePartitions,
            o => $"monitor 1 owns [{string.Join(",", o.One)}], monitor 2 owns [{string.Join(",", o.Two)}]",
            Logs,
            cancellationToken: ct);

        // --- Caught up: batch 1 processed and committed ---
        using var traffic = new DemoTraffic(run.BootstrapServers, run.Topic, HighRisk);
        var batch1 = await traffic.SendAllScenariosAsync();
        var count1 = batch1.Sum(s => s.Batch.Transactions.Count);
        await Wait.UntilAsync(
            $"batch 1 ({count1} transactions) to be processed by the two monitors and committed",
            async () => (Processed: one.Stats.Snapshot().Processed + two.Stats.Snapshot().Processed,
                Committed: (await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions)).Values.Sum()),
            o => o.Processed == count1 && o.Committed == count1,
            o => $"processed {o.Processed}, committed offsets total {o.Committed}",
            Logs,
            cancellationToken: ct);
        var committedBefore = await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions);

        // --- The database freezes; more traffic; a monitor pauses ---
        await postgres.PauseAsync(ct);
        List<SentBatch> batch2;
        MonitorHarness stays;
        try
        {
            batch2 = await traffic.SendAllScenariosAsync();

            var paused = await Wait.UntilAsync(
                "a monitor to report it is paused (database outage)",
                () => Task.FromResult((One: one.Stats.Snapshot().Paused, Two: two.Stats.Snapshot().Paused)),
                p => p.One || p.Two,
                p => $"monitor 1 paused={p.One}, monitor 2 paused={p.Two}",
                Logs,
                cancellationToken: ct);
            stays = paused.One ? one : two;
            var leaves = paused.One ? two : one;
            var moving = Owned(leaves);
            var processedBefore = stays.Stats.Snapshot().Processed;

            // --- The other monitor leaves (Ctrl+C) during the outage: its partitions move to the paused one ---
            await leaves.StopAsync(ct);
            await Wait.UntilAsync(
                $"the remaining monitor to take over [{string.Join(",", moving)}] and pause it",
                () => Task.FromResult((Owned: Owned(stays), Paused: PausedDuringOutage(stays))),
                o => o.Owned.Count == TestRun.SourcePartitions && moving.All(o.Paused.Contains),
                o => $"owns [{string.Join(",", o.Owned)}], paused during the outage [{string.Join(",", o.Paused)}]",
                Logs,
                cancellationToken: ct);

            await Wait.HoldsForAsync(
                "the remaining monitor to stay paused, process nothing, dead-letter nothing and commit nothing",
                async () =>
                {
                    var stats = stays.Stats.Snapshot();
                    if (!stats.Paused)
                    {
                        return $"monitor resumed: {stats}";
                    }

                    if (stats.Processed != processedBefore || stats.DeadLettered != 0)
                    {
                        return $"processed or dead-lettered during the outage: {stats}";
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
                TimeSpan.FromSeconds(6),
                ct);
        }
        finally
        {
            await postgres.UnpauseAsync(CancellationToken.None);
        }

        // --- The database is back: one monitor catches up with everything, once ---
        var total = count1 + batch2.Sum(s => s.Batch.Transactions.Count);
        var highs = kafka.HighWatermarks(run.Topic);
        await Wait.UntilAsync(
            $"all {total} transactions stored, the monitor resumed and every offset committed",
            async () =>
            {
                var db = await DbState.ReadAsync(run, ct);
                var committed = await kafka.CommittedOffsetsAsync(run.GroupId, run.Topic, TestRun.SourcePartitions);
                return (db.TransactionIds.Count, stays.Stats.Snapshot().Paused, Committed: committed.Values.Sum());
            },
            o => o.Count == total && !o.Paused && o.Committed == highs.Values.Sum(),
            o => $"{o.Count} transactions stored, paused={o.Paused}, committed total {o.Committed} of {highs.Values.Sum()}",
            Logs,
            cancellationToken: ct);

        await stays.StopAsync(ct);

        // What the remaining monitor went through, for the test output: which of the two pause paths ran is a race.
        foreach (var e in stays.Logs.Events(AssignedEvent, RevokedEvent, OutagePausedEvent, OutageResumedEvent, HeldDroppedEvent, StrayRewoundEvent, PausedNewlyAssignedEvent))
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{e.Id}: {e.Text}");
        }

        Assert.NotEmpty(stays.Logs.Events(OutageResumedEvent));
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
        Assert.Equal(0, one.Stats.Snapshot().DeadLettered + two.Stats.Snapshot().DeadLettered);

        var output = new StringWriter(CultureInfo.InvariantCulture);
        var reportSource = new ReportDataSource(Options.Create(stays.Settings), stays.Db);
        var exitCode = await new ReportCommand(reportSource, TimeProvider.System, output).RunAsync(ct);
        Assert.True(exitCode == ReportCommand.AllChecksPassed, $"report exit code {exitCode}:{Environment.NewLine}{output}");
    }

    // MonitorLog event ids.
    private const int AssignedEvent = 3210;
    private const int RevokedEvent = 3211;
    private const int OutagePausedEvent = 3500;
    private const int OutageResumedEvent = 3502;
    private const int HeldDroppedEvent = 3503;
    private const int StrayRewoundEvent = 3504;
    private const int PausedNewlyAssignedEvent = 3505;

    /// <summary>What the monitor owns, from its last "Assigned … now owns" or "Revoked … keeps" line.</summary>
    private static List<int> Owned(MonitorHarness monitor) =>
        monitor.Logs.Events(AssignedEvent, RevokedEvent).LastOrDefault() switch
        {
            { Id: AssignedEvent } e => e.Partitions("Owned"),
            { Id: RevokedEvent } e => e.Partitions("Kept"),
            _ => [],
        };

    /// <summary>
    /// Partitions paused during an outage after it started: newly assigned ones (3505), or one whose message came out
    /// of Consume() first and was rewound and paused instead (3504). Which of the two happens is a race with the fetch.
    /// </summary>
    private static List<int> PausedDuringOutage(MonitorHarness monitor) =>
        monitor.Logs.Events(PausedNewlyAssignedEvent).SelectMany(e => e.Partitions("Added"))
            .Concat(monitor.Logs.Events(StrayRewoundEvent).Select(e => Convert.ToInt32(e.Values["StrayPartition"], CultureInfo.InvariantCulture)))
            .Distinct()
            .Order()
            .ToList();

    private static Task<Testcontainers.PostgreSql.PostgreSqlContainer> StartPostgresAsync(CancellationToken cancellationToken) =>
        InfrastructureFixture.StartPrivatePostgresAsync(cancellationToken);

    private static string Show(Dictionary<int, long> offsets) =>
        string.Join(", ", offsets.OrderBy(o => o.Key).Select(o => string.Create(CultureInfo.InvariantCulture, $"p{o.Key}@{o.Value}")));
}
