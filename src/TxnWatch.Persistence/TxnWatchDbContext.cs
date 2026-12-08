using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TxnWatch.Domain.Rules;

namespace TxnWatch.Persistence;

/// <summary>
/// TxnWatch's tables: <c>transactions</c> (also the monitor's inbox) and <c>alerts</c>. One model for both apps: the
/// monitor creates a context per unit of work (<see cref="IDbContextFactory{TContext}"/>, so a retry starts from a clean
/// context); the API gets one per request. Only the monitor applies migrations.
/// </summary>
public sealed class TxnWatchDbContext(DbContextOptions<TxnWatchDbContext> options) : DbContext(options)
{
    /// <summary>The name EF Core's SQLite provider reports; compared as text so this project needs no SQLite package.</summary>
    public const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>
    /// Open: every review field null. Closed: who (oid), when, outcome and reason all set; the name may be null (the oid
    /// is the audit key, the name a readable snapshot). Plain SQL that PostgreSQL and SQLite both accept.
    /// </summary>
    public const string ReviewFieldsCheckName = "ck_alerts_review_fields";

    public const string ReviewFieldsCheckSql =
        "(status = 'Open' AND closed_at IS NULL AND closed_by_oid IS NULL AND closed_by_name IS NULL AND outcome IS NULL AND close_reason IS NULL)" +
        " OR (status = 'Closed' AND closed_at IS NOT NULL AND closed_by_oid IS NOT NULL AND outcome IS NOT NULL AND close_reason IS NOT NULL)";

    public const int ClosedByNameMaxLength = 200;

    public const int CloseReasonMaxLength = 1000;

    public DbSet<TransactionRow> Transactions => Set<TransactionRow>();

    public DbSet<AlertRow> Alerts => Set<AlertRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        configurationBuilder.Conventions.Add(_ => new SnakeCaseNamingConvention());

        // Enums are stored as their names, for the same reason as on the wire: an integer means nothing to
        // someone reading the table, and reordering the C# enum would silently change what stored rows mean.
        configurationBuilder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);

        // SQLite has no date/time type: EF stores DateTimeOffset as TEXT there and refuses to compare or order it
        // ("WHERE created_at >= @from", "ORDER BY created_at"). The API's handler tests run on SQLite now, and M5 runs the API
        // on it. So on SQLite only, store UTC ticks as INTEGER: exact (100 ns) and ordered by instant. Not EF's
        // DateTimeOffsetToBinaryConverter: it keeps 0.1 ms (a µs closed_at wouldn't round-trip) and orders by local
        // clock time (measured). The Npgsql model is untouched; the "no pending model changes" test proves it.
        if (Database.ProviderName == SqliteProviderName)
        {
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<TransactionRow>(t =>
        {
            t.ToTable("transactions");
            t.HasKey(x => x.TransactionId);

            // Money: numeric(18,2), i.e. up to 9,999,999,999,999,999.99. Never a float.
            t.Property(x => x.Amount).HasPrecision(PostgresPrecision.AmountPrecision, PostgresPrecision.AmountScale);
            t.Property(x => x.Currency).HasMaxLength(3).IsFixedLength();
            t.Property(x => x.CounterpartyCountry).HasMaxLength(2).IsFixedLength();

            // W3C TraceId: 32 lowercase hex. No index: lookups go row → trace_id → Splunk, not the reverse.
            t.Property(x => x.TraceId).HasMaxLength(32);

            // The history query: one account, a range of event time.
            t.HasIndex(x => new { x.AccountId, x.OccurredAt });
        });

        modelBuilder.Entity<AlertRow>(a =>
        {
            a.ToTable("alerts");
            a.HasKey(x => x.Id);
            a.Property(x => x.RuleId).HasMaxLength(64);
            a.Property(x => x.Status).HasDefaultValue(AlertStatus.Open);
            a.Property(x => x.TraceId).HasMaxLength(32);
            a.Property(x => x.ClosedByName).HasMaxLength(ClosedByNameMaxLength);
            a.Property(x => x.CloseReason).HasMaxLength(CloseReasonMaxLength);

            // The database refuses a half-closed alert, whatever code writes it (a bug, a hand-written UPDATE).
            a.ToTable(t => t.HasCheckConstraint(ReviewFieldsCheckName, ReviewFieldsCheckSql));

            // An alert can't outlive the transaction it is about, and deleting a transaction must not
            // silently take its alerts with it.
            a.HasOne<TransactionRow>().WithMany().HasForeignKey(x => x.TransactionId).OnDelete(DeleteBehavior.Restrict);

            // Safety net behind the inbox gate: one alert per rule per transaction, enforced by the database.
            a.HasIndex(x => new { x.TransactionId, x.RuleId }).IsUnique();
            a.HasIndex(x => x.AccountId);

            // The reviewer queue: Open alerts, newest first (GET /alerts' default).
            a.HasIndex(x => new { x.Status, x.CreatedAt });
        });
    }
}

/// <summary>
/// SQLite only: a <see cref="DateTimeOffset"/> as its UTC ticks (INTEGER). Comparable and orderable by instant, exact to
/// 100 ns. The offset isn't kept: values come back as UTC, which is what PostgreSQL's <c>timestamptz</c> does too.
/// </summary>
public sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
    value => value.UtcTicks,
    ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
