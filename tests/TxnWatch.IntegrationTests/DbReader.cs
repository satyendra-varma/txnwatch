using Microsoft.EntityFrameworkCore;

namespace TxnWatch.IntegrationTests;

/// <summary>What is in a test's database, read with a plain context (not the monitor's).</summary>
internal sealed record DbState(
    IReadOnlyList<Guid> TransactionIds,
    IReadOnlyList<(Guid Id, Guid TransactionId, string RuleId, string AccountId)> Alerts)
{
    public int DuplicateAlertPairs => Alerts.GroupBy(a => (a.TransactionId, a.RuleId)).Count(g => g.Count() > 1);

    public override string ToString() => $"{TransactionIds.Count} transactions, {Alerts.Count} alerts";

    public static async Task<DbState> ReadAsync(TestRun run, CancellationToken cancellationToken)
    {
        await using var db = MonitorHarness.OpenContext(run);
        var transactions = await db.Transactions.AsNoTracking().Select(t => t.TransactionId).ToListAsync(cancellationToken);
        var alerts = await db.Alerts.AsNoTracking()
            .Select(a => new { a.Id, a.TransactionId, a.RuleId, a.AccountId })
            .ToListAsync(cancellationToken);

        return new DbState(
            [.. transactions.Order()],
            [.. alerts.Select(a => (a.Id, a.TransactionId, a.RuleId, a.AccountId)).OrderBy(a => a.Id)]);
    }
}
