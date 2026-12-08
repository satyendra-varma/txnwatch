using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// The API's model on SQLite in memory, for the handler tests: fast, no Docker, and the provider M5 runs the API on, so
/// these tests also prove the handlers' LINQ translates there. The open connection is the database: it lives exactly as
/// long as the test. Schema from the model (<c>EnsureCreated</c>), foreign key and check constraint included.
/// </summary>
internal sealed class AlertDb : IDisposable
{
    public static readonly DateTimeOffset Base = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection connection = new("DataSource=:memory:");

    public AlertDb()
    {
        connection.Open();
        using var db = NewContext();
        db.Database.EnsureCreated();
    }

    public void Dispose() => connection.Dispose();

    /// <summary>A new context on the same database, as the API's scoped context is one per request.</summary>
    public TxnWatchDbContext NewContext() =>
        new(new DbContextOptionsBuilder<TxnWatchDbContext>().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);

    /// <summary>Adds a transaction and an alert on it (the foreign key needs both). Returns the alert's id.</summary>
    public async Task<Guid> AddAlertAsync(
        Guid? id = null,
        DateTimeOffset? createdAt = null,
        string ruleId = "R1-STRUCTURING",
        string? traceId = "0123456789abcdef0123456789abcdef",
        Action<AlertRow>? configure = null)
    {
        var at = createdAt ?? Base;
        var transaction = new TransactionRow
        {
            TransactionId = Guid.NewGuid(),
            AccountId = "ACC-000001",
            OccurredAt = at.AddMinutes(-1),
            Amount = 9_500.25m,
            Currency = "CAD",
            Type = TransactionType.CashDeposit,
            Channel = Channel.Branch,
            CounterpartyCountry = "CA",
            SourcePartition = 2,
            SourceOffset = 41,
            ProcessedAt = at,
            TraceId = traceId,
        };
        var alert = new AlertRow
        {
            Id = id ?? Guid.NewGuid(),
            TransactionId = transaction.TransactionId,
            AccountId = transaction.AccountId,
            RuleId = ruleId,
            Reason = "Deposits just under the reporting threshold.",
            RelatedTransactionIds = [Guid.NewGuid()],
            CreatedAt = at,
            TraceId = traceId,
        };
        configure?.Invoke(alert);

        await using var db = NewContext();
        db.Transactions.Add(transaction);
        db.Alerts.Add(alert);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return alert.Id;
    }

    /// <summary>An alert that was closed before the test started (all review fields set, as the check constraint demands).</summary>
    public Task<Guid> AddClosedAlertAsync(
        Guid closedByOid, string? closedByName, DateTimeOffset closedAt, AlertOutcome outcome, string reason, DateTimeOffset? createdAt = null, string ruleId = "R1-STRUCTURING") =>
        AddAlertAsync(createdAt: createdAt, ruleId: ruleId, configure: a =>
        {
            a.Status = AlertStatus.Closed;
            a.ClosedAt = closedAt;
            a.ClosedByOid = closedByOid;
            a.ClosedByName = closedByName;
            a.Outcome = outcome;
            a.CloseReason = reason;
        });

    public async Task<AlertRow> ReadAlertAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.Alerts.SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
    }
}
