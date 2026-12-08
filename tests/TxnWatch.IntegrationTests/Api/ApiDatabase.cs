using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// One test class's own database in the shared PostgreSQL container (the same isolation as <see cref="TestRun"/>: shared
/// container, private database). The test plays the Monitor, the schema's owner: it applies the migrations, because the API
/// never does. Then it seeds alerts and their transactions.
/// </summary>
internal sealed class ApiDatabase
{
    private ApiDatabase(string connectionString) => ConnectionString = connectionString;

    public string ConnectionString { get; }

    public static async Task<ApiDatabase> CreateAsync(PostgreSqlContainer postgres, bool migrate, CancellationToken cancellationToken)
    {
        var name = $"txnwatch_api_{Guid.NewGuid():N}"[..28];
        await using (var admin = new NpgsqlConnection(postgres.GetConnectionString()))
        {
            await admin.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Database = name,
            Timeout = 15,
            CommandTimeout = 30,

            // The shared container allows 100 connections in total and a dozen test classes run at once, each with its own
            // host and its own pool (Npgsql's default is 100 per connection string: "53300: too many clients"). A small
            // pool is plenty for a test, and idle connections go back quickly.
            MaxPoolSize = 6,
            ConnectionIdleLifetime = 5,
            ConnectionPruningInterval = 1,
        }.ConnectionString;

        var database = new ApiDatabase(connectionString);
        if (migrate)
        {
            await using var db = database.NewContext();
            await db.Database.MigrateAsync(cancellationToken);
        }

        return database;
    }

    /// <summary>Closes this database's pooled connections, so a finished test class doesn't hold any of the container's 100.</summary>
    public void ClearPool()
    {
        using var connection = new NpgsqlConnection(ConnectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    public TxnWatchDbContext NewContext() =>
        new(new DbContextOptionsBuilder<TxnWatchDbContext>().UseNpgsql(ConnectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);

    /// <summary>An open alert and the transaction it is about (the foreign key needs both). Returns the alert's id.</summary>
    public async Task<Guid> SeedAlertAsync(
        DateTimeOffset? createdAt = null,
        string ruleId = "R1-STRUCTURING",
        string? traceId = "0123456789abcdef0123456789abcdef",
        Action<AlertRow>? configure = null)
    {
        var at = PostgresPrecision.ToMicroseconds(createdAt ?? DateTimeOffset.UtcNow.AddHours(-1));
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
            Id = Guid.CreateVersion7(at),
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
        await db.SaveChangesAsync();
        return alert.Id;
    }

    public async Task<AlertRow> ReadAlertAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.Alerts.SingleAsync(a => a.Id == id);
    }
}
