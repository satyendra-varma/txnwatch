using Microsoft.EntityFrameworkCore;
using TxnWatch.Domain.Rules;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.Monitor.Persistence;

/// <summary>
/// The monitor's tables: <c>transactions</c> (also the inbox) and <c>alerts</c>. Created per unit of work by
/// <see cref="IDbContextFactory{TContext}"/>: a retry after a failed attempt starts from a clean context.
/// </summary>
internal sealed class MonitorDbContext(DbContextOptions<MonitorDbContext> options) : DbContext(options)
{
    public DbSet<TransactionRow> Transactions => Set<TransactionRow>();

    public DbSet<AlertRow> Alerts => Set<AlertRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        configurationBuilder.Conventions.Add(_ => new SnakeCaseNamingConvention());

        // Enums are stored as their names, for the same reason as on the wire: an integer means nothing to
        // someone reading the table, and reordering the C# enum would silently change what stored rows mean.
        configurationBuilder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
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

            // An alert can't outlive the transaction it is about, and deleting a transaction must not
            // silently take its alerts with it.
            a.HasOne<TransactionRow>().WithMany().HasForeignKey(x => x.TransactionId).OnDelete(DeleteBehavior.Restrict);

            // Safety net behind the inbox gate: one alert per rule per transaction, enforced by the database.
            a.HasIndex(x => new { x.TransactionId, x.RuleId }).IsUnique();
            a.HasIndex(x => x.AccountId);
        });
    }
}
