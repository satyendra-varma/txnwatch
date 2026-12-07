using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.UnitTests.Persistence;

/// <summary>
/// The shared model on SQLite (in memory): what the API's handler tests and M5 rely on. Timestamps round-trip exactly and
/// compare by instant, and the review check constraint is portable SQL.
/// </summary>
public sealed class SqliteModelTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection connection = new("DataSource=:memory:");

    public SqliteModelTests()
    {
        // An in-memory database lives as long as its connection: keep one open for the whole test.
        connection.Open();
        using var db = NewContext();
        db.Database.EnsureCreated();
    }

    public void Dispose() => connection.Dispose();

    private TxnWatchDbContext NewContext() =>
        new(new DbContextOptionsBuilder<TxnWatchDbContext>().UseSqlite(connection).Options);

    [Fact]
    public void Model_OnSqlite_EveryDateTimeOffsetUsesUtcTicks()
    {
        using var db = NewContext();

        var dates = db.Model.GetEntityTypes().SelectMany(e => e.GetProperties())
            .Where(p => (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType) == typeof(DateTimeOffset)).ToList();

        Assert.Equal(4, dates.Count);
        Assert.All(dates, p => Assert.IsType<UtcTicksConverter>(p.GetValueConverter()));
    }

    [Fact]
    public async Task Timestamps_RoundTripToTheMicrosecond_AndCompareByInstant()
    {
        var precise = At.AddTicks(1_234_560); // .123456: what PostgresPrecision.ToMicroseconds produces
        await using (var db = NewContext())
        {
            db.Transactions.Add(Transaction(At));
            db.Alerts.AddRange(Alert(precise, "R1"), Alert(precise.AddMinutes(5), "R2"), Alert(precise.AddMinutes(-5), "R3"));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = NewContext();
        var stored = await read.Alerts.SingleAsync(a => a.RuleId == "R1", TestContext.Current.CancellationToken);
        var newestFirst = await read.Alerts.Where(a => a.CreatedAt >= precise.AddMinutes(-1))
            .OrderByDescending(a => a.CreatedAt).Select(a => a.RuleId).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(precise, stored.CreatedAt);
        Assert.Equal(TimeSpan.Zero, stored.CreatedAt.Offset);
        Assert.Equal(["R2", "R1"], newestFirst);
    }

    [Fact]
    public async Task ReviewCheckConstraint_RefusesAHalfClosedAlert()
    {
        await using var db = NewContext();
        db.Transactions.Add(Transaction(At));
        var alert = Alert(At, "R1");
        alert.Status = AlertStatus.Closed;
        alert.ClosedAt = At.AddHours(1); // no oid, outcome or reason
        db.Alerts.Add(alert);

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));

        Assert.Contains("CHECK constraint failed: ck_alerts_review_fields", ex.InnerException?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewCheckConstraint_AcceptsAClosedAlertWithoutAName()
    {
        await using var db = NewContext();
        db.Transactions.Add(Transaction(At));
        var alert = Alert(At, "R1");
        alert.Status = AlertStatus.Closed;
        alert.ClosedAt = At.AddHours(1);
        alert.ClosedByOid = Guid.NewGuid();
        alert.Outcome = AlertOutcome.FalsePositive;
        alert.CloseReason = "Known payroll pattern for this employer.";
        db.Alerts.Add(alert);

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Null((await db.Alerts.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).ClosedByName);
    }

    private static readonly Guid TransactionId = Guid.CreateVersion7(At);

    private static TransactionRow Transaction(DateTimeOffset at) => new()
    {
        TransactionId = TransactionId,
        AccountId = "ACC-000001",
        OccurredAt = at,
        Amount = 10_000.00m,
        Currency = "CAD",
        Type = TransactionType.CashDeposit,
        Channel = Channel.Branch,
        CounterpartyCountry = "CA",
        SourcePartition = 0,
        SourceOffset = 1,
        ProcessedAt = at,
    };

    private static AlertRow Alert(DateTimeOffset createdAt, string ruleId) => new()
    {
        Id = Guid.CreateVersion7(createdAt),
        TransactionId = TransactionId,
        AccountId = "ACC-000001",
        RuleId = ruleId,
        Reason = "test",
        RelatedTransactionIds = [],
        CreatedAt = createdAt,
    };
}
