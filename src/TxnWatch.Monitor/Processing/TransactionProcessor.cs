using Microsoft.EntityFrameworkCore;
using Polly;
using Polly.Registry;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Monitor.Persistence;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// Where a message came from, for traceability columns and the report. DemoScenario is never used by rules.
/// TraceId is the "process transactions" activity's: the generator's TraceId, or a new one when the message
/// carried no valid traceparent.
/// </summary>
internal readonly record struct MessageSource(int Partition, long Offset, string? DemoScenario, string? TraceId = null);

internal enum ProcessOutcome
{
    /// <summary>First delivery: the transaction and its alerts are committed.</summary>
    Processed,

    /// <summary>A redelivery of a message that was already committed with its alerts: nothing to do.</summary>
    AlreadyProcessed,

    /// <summary>The TransactionId was already processed with different content: refuse it (DLQ, ValidationFailed).</summary>
    Conflict,
}

internal sealed record ProcessResult(ProcessOutcome Outcome, IReadOnlyList<Alert> Alerts, string? ConflictReason = null)
{
    public static ProcessResult AlreadyProcessed { get; } = new(ProcessOutcome.AlreadyProcessed, []);
}

/// <summary>
/// One database transaction per message, with the transaction row as the inbox:
/// <list type="number">
/// <item><c>INSERT … ON CONFLICT (transaction_id) DO NOTHING</c>. One row inserted means first delivery. Zero means
/// it was committed before, together with its alerts, so a redelivery after a crash is recognised here.</item>
/// <item>First delivery: read the account's history for the engine's look-back, evaluate, add the alerts, COMMIT.</item>
/// </list>
/// The whole unit of work runs inside a Polly retry pipeline for transient errors, each attempt with a fresh
/// DbContext. Two monitors processing the same message at once (a zombie after a rebalance) are serialized by the
/// primary key: the second INSERT waits for the first transaction, then sees the conflict.
/// </summary>
internal sealed class TransactionProcessor(
    IDbContextFactory<MonitorDbContext> contextFactory,
    AmlRuleEngine engine,
    ResiliencePipelineProvider<string> pipelines,
    TimeProvider time)
{
    public const string PipelineName = "monitor-database";

    private readonly ResiliencePipeline pipeline = pipelines.GetPipeline(PipelineName);

    public async Task<ProcessResult> ProcessAsync(Transaction transaction, MessageSource source, CancellationToken cancellationToken)
    {
        var current = PostgresPrecision.Normalize(transaction);
        return await pipeline.ExecuteAsync(
            static async (state, token) => await state.Self.ProcessOnceAsync(state.Current, state.Source, token),
            (Self: this, Current: current, Source: source),
            cancellationToken);
    }

    private async ValueTask<ProcessResult> ProcessOnceAsync(Transaction t, MessageSource source, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var dbTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();

        // Interpolated SQL: EF turns every {value} into a parameter. Nothing is concatenated.
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO transactions (transaction_id, account_id, occurred_at, amount, currency, type, channel,
                                      counterparty_country, demo_scenario, source_partition, source_offset, processed_at, trace_id)
            VALUES ({t.TransactionId}, {t.AccountId}, {t.OccurredAt}, {t.Amount}, {t.Currency}, {t.Type.ToString()},
                    {t.Channel.ToString()}, {t.CounterpartyCountry}, {source.DemoScenario}, {source.Partition}, {source.Offset}, {now},
                    {source.TraceId})
            ON CONFLICT (transaction_id) DO NOTHING
            """, cancellationToken);

        if (inserted == 0)
        {
            var stored = await db.Transactions.AsNoTracking().SingleAsync(x => x.TransactionId == t.TransactionId, cancellationToken);
            var differences = Differences(stored.ToDomain(), t);
            return differences.Count == 0
                ? ProcessResult.AlreadyProcessed
                : new ProcessResult(ProcessOutcome.Conflict, [],
                    $"TransactionId {t.TransactionId} was already processed with different content ({string.Join(", ", differences)}); the stored row is kept.");
        }

        var from = t.OccurredAt - engine.MaxLookBack;
        var history = await db.Transactions.AsNoTracking()
            .Where(x => x.AccountId == t.AccountId
                && x.OccurredAt >= from
                && x.OccurredAt <= t.OccurredAt
                && x.TransactionId != t.TransactionId)
            .ToListAsync(cancellationToken);

        var alerts = engine.Evaluate(t, history.ConvertAll(row => row.ToDomain()));
        if (alerts.Count > 0)
        {
            db.Alerts.AddRange(alerts.Select(a => AlertRow.From(a, now, source.TraceId)));
            await db.SaveChangesAsync(cancellationToken);
        }

        await dbTransaction.CommitAsync(cancellationToken);
        return new ProcessResult(ProcessOutcome.Processed, alerts);
    }

    /// <summary>Business fields that differ between the stored row and a redelivered message (event time at storage precision).</summary>
    internal static List<string> Differences(Transaction stored, Transaction incoming)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(incoming);

        var differences = new List<string>();
        Compare(stored.AccountId, incoming.AccountId, nameof(Transaction.AccountId));
        Compare(stored.OccurredAt, PostgresPrecision.ToMicroseconds(incoming.OccurredAt), nameof(Transaction.OccurredAt));
        Compare(stored.Amount, incoming.Amount, nameof(Transaction.Amount));
        Compare(stored.Currency, incoming.Currency, nameof(Transaction.Currency));
        Compare(stored.Type, incoming.Type, nameof(Transaction.Type));
        Compare(stored.Channel, incoming.Channel, nameof(Transaction.Channel));
        Compare(stored.CounterpartyCountry, incoming.CounterpartyCountry, nameof(Transaction.CounterpartyCountry));
        return differences;

        void Compare<T>(T a, T b, string field)
        {
            if (!EqualityComparer<T>.Default.Equals(a, b))
            {
                differences.Add(field);
            }
        }
    }
}
