using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using TxnWatch.Persistence;

namespace TxnWatch.UnitTests.Persistence;

/// <summary>The EF model, checked without a database: names, money type, constraints, migration in sync.</summary>
public partial class TxnWatchModelTests
{
    private static TxnWatchDbContext NewContext() =>
        new(new DbContextOptionsBuilder<TxnWatchDbContext>().UseNpgsql("Host=unused.invalid;Database=unused").Options);

    /// <summary>Check constraints exist only in the design-time model (what migrations see), not the read-optimized one.</summary>
    private static IModel DesignTimeModel(TxnWatchDbContext db) => db.GetService<IDesignTimeModel>().Model;

    [Fact]
    public void Model_EveryTableColumnKeyAndIndexName_IsSnakeCase()
    {
        using var db = NewContext();
        var names = new List<string>();

        foreach (var entity in db.Model.GetEntityTypes())
        {
            names.Add(entity.GetTableName()!);
            names.AddRange(entity.GetProperties().Select(p => p.GetColumnName()));
            names.AddRange(entity.GetKeys().Select(k => k.GetName()!));
            names.AddRange(entity.GetForeignKeys().Select(fk => fk.GetConstraintName()!));
            names.AddRange(entity.GetIndexes().Select(i => i.GetDatabaseName()!));
        }

        names.AddRange(DesignTimeModel(db).GetEntityTypes().SelectMany(e => e.GetCheckConstraints()).Select(c => c.Name!));

        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.Matches(SnakeCase(), n));
        Assert.Contains("transactions", names);
        Assert.Contains("related_transaction_ids", names);
        Assert.Contains("closed_by_oid", names);
        Assert.Contains("closed_by_name", names);
        Assert.Contains("close_reason", names);
        Assert.Contains("ck_alerts_review_fields", names);
        Assert.Contains("ix_alerts_status_created_at", names);
        Assert.DoesNotContain("closed_by", names);
    }

    [Fact]
    public void Model_Amount_IsNumeric18Comma2()
    {
        using var db = NewContext();
        var amount = db.Model.FindEntityType(typeof(TransactionRow))!.FindProperty(nameof(TransactionRow.Amount))!;

        Assert.Equal("numeric(18,2)", amount.GetColumnType());
    }

    [Fact]
    public void Model_Alerts_UniquePerTransactionAndRule()
    {
        using var db = NewContext();
        var alerts = db.Model.FindEntityType(typeof(AlertRow))!;

        var unique = Assert.Single(alerts.GetIndexes(), i => i.IsUnique);
        Assert.Equal(["transaction_id", "rule_id"], unique.Properties.Select(p => p.GetColumnName()));
    }

    [Fact]
    public void Model_Enums_AreStoredAsStrings()
    {
        using var db = NewContext();
        IReadOnlyProperty[] enums =
        [
            db.Model.FindEntityType(typeof(TransactionRow))!.FindProperty(nameof(TransactionRow.Type))!,
            db.Model.FindEntityType(typeof(TransactionRow))!.FindProperty(nameof(TransactionRow.Channel))!,
            db.Model.FindEntityType(typeof(AlertRow))!.FindProperty(nameof(AlertRow.Status))!,
            db.Model.FindEntityType(typeof(AlertRow))!.FindProperty(nameof(AlertRow.Outcome))!,
        ];

        Assert.All(enums, p => Assert.Equal("character varying(32)", p.GetColumnType()));
    }

    [Fact]
    public void Model_TraceIds_AreNullableVarchar32WithoutIndex()
    {
        using var db = NewContext();
        IReadOnlyEntityType[] tables =
        [
            db.Model.FindEntityType(typeof(TransactionRow))!,
            db.Model.FindEntityType(typeof(AlertRow))!,
        ];

        Assert.All(tables, table =>
        {
            var traceId = table.FindProperty("TraceId")!;
            Assert.Equal("trace_id", traceId.GetColumnName());
            Assert.Equal("character varying(32)", traceId.GetColumnType());
            Assert.True(traceId.IsNullable); // rows from before M3 have none
            Assert.DoesNotContain(table.GetIndexes(), i => i.Properties.Contains(traceId));
        });
    }

    [Fact]
    public void Model_ReviewColumns_AreNullableWithTheirSizes()
    {
        using var db = NewContext();
        var alerts = db.Model.FindEntityType(typeof(AlertRow))!;

        (string Property, string ColumnType)[] expected =
        [
            (nameof(AlertRow.ClosedAt), "timestamp with time zone"),
            (nameof(AlertRow.ClosedByOid), "uuid"),
            (nameof(AlertRow.ClosedByName), "character varying(200)"),
            (nameof(AlertRow.Outcome), "character varying(32)"),
            (nameof(AlertRow.CloseReason), "character varying(1000)"),
        ];

        Assert.All(expected, e =>
        {
            var property = alerts.FindProperty(e.Property)!;
            Assert.Equal(e.ColumnType, property.GetColumnType());
            Assert.True(property.IsNullable, e.Property); // every review field is null while the alert is Open
        });
    }

    [Fact]
    public void Model_Alerts_HaveTheReviewCheckConstraintAndTheQueueIndex()
    {
        using var db = NewContext();
        var alerts = DesignTimeModel(db).FindEntityType(typeof(AlertRow))!;

        var check = Assert.Single(alerts.GetCheckConstraints());
        Assert.Equal(TxnWatchDbContext.ReviewFieldsCheckName, check.Name);
        Assert.Equal(TxnWatchDbContext.ReviewFieldsCheckSql, check.Sql);

        var queue = Assert.Single(alerts.GetIndexes(), i => i.GetDatabaseName() == "ix_alerts_status_created_at");
        Assert.Equal(["status", "created_at"], queue.Properties.Select(p => p.GetColumnName()));
        Assert.False(queue.IsUnique);
    }

    [Fact]
    public void Model_OnPostgres_DateTimeOffsetsHaveNoConverter()
    {
        // The SQLite-only converter must not leak into the PostgreSQL model (timestamptz stays timestamptz).
        using var db = NewContext();

        var dates = db.Model.GetEntityTypes().SelectMany(e => e.GetProperties())
            .Where(p => (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType) == typeof(DateTimeOffset)).ToList();

        Assert.Equal(4, dates.Count); // occurred_at, processed_at, created_at, closed_at
        Assert.All(dates, p => Assert.Null(p.GetValueConverter()));
    }

    [Fact]
    public void Migrations_MatchTheModel()
    {
        // Fails when someone changes the model and forgets `dotnet ef migrations add` (MigrateAsync would refuse too).
        using var db = NewContext();

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("TransactionId", "transaction_id")]
    [InlineData("RelatedTransactionIds", "related_transaction_ids")]
    [InlineData("PK_transactions", "pk_transactions")]
    [InlineData("FK_alerts_transactions_TransactionId", "fk_alerts_transactions_transaction_id")]
    [InlineData("IX_alerts_TransactionId_RuleId", "ix_alerts_transaction_id_rule_id")]
    [InlineData("IOError", "io_error")]
    [InlineData("Utf8Name", "utf8_name")]
    [InlineData("already_snake", "already_snake")]
    public void ToSnakeCase_ConvertsPascalCaseAndAcronyms(string input, string expected) =>
        Assert.Equal(expected, SnakeCaseNamingConvention.ToSnakeCase(input));

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCase();
}
