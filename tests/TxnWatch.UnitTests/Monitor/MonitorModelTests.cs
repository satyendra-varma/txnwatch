using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using TxnWatch.Monitor.Persistence;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>The EF model, checked without a database: names, money type, constraints, migration in sync.</summary>
public partial class MonitorModelTests
{
    private static MonitorDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MonitorDbContext>().UseNpgsql("Host=unused.invalid;Database=unused").Options);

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

        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.Matches(SnakeCase(), n));
        Assert.Contains("transactions", names);
        Assert.Contains("related_transaction_ids", names);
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
