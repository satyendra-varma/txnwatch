using System.Text;
using TxnWatch.Contracts;
using TxnWatch.Generator.Traffic;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Generator;

/// <summary>
/// Each broken message, run through the monitor's own parser: the generator's promise ("this one ends up as X")
/// is checked against the code that decides.
/// </summary>
public class BrokenMessageCatalogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Names() => [.. BrokenMessageNames.All];

    private static BrokenMessage Build(string name)
    {
        Assert.True(BrokenMessageCatalog.TryGet(name, out var definition));
        return definition.Build("DEMO-0123456789", Now, "CAD");
    }

    [Fact]
    public void All_MatchesTheContractNamesInOrder() =>
        Assert.Equal(BrokenMessageNames.All, BrokenMessageCatalog.All.Select(d => d.Name));

    [Fact]
    public void Names_NeverCollideWithAmlScenarios() =>
        Assert.Empty(BrokenMessageNames.All.Intersect(ScenarioCatalog.All.Select(s => s.Name)));

    [Fact]
    public void ExpectedReasons_CoverEveryDeadLetterReasonOnce() =>
        Assert.Equal(DeadLetterReasons.All.Order(), BrokenMessageCatalog.All.Select(d => d.ExpectedReason).Order());

    [Theory]
    [MemberData(nameof(Names))]
    public void Build_UsesTheGivenAccountAsKeyAndAFreshTransactionId(string name)
    {
        var message = Build(name);

        Assert.Equal(name, message.Name);
        Assert.Equal("DEMO-0123456789", message.AccountId);
        Assert.Equal(7, message.TransactionId.Version);
        Assert.NotEmpty(message.Body);
    }

    [Theory]
    [InlineData(BrokenMessageNames.BrokenJson)]
    [InlineData(BrokenMessageNames.BrokenSchemaVersion)]
    [InlineData(BrokenMessageNames.BrokenAmount)]
    public void MonitorParser_RejectsWithTheExpectedReason(string name)
    {
        var message = Build(name);

        var result = MessageParser.Parse(Encoding.UTF8.GetBytes(message.AccountId), message.Body);

        var rejected = Assert.IsType<RejectedMessage>(result);
        Assert.Equal(BrokenMessageNames.ExpectedReason(name), rejected.Reason);
    }

    [Fact]
    public void MonitorParser_AcceptsTheOverflow_OnlyTheDatabaseRefusesIt()
    {
        var message = Build(BrokenMessageNames.BrokenOverflow);

        var parsed = Assert.IsType<ParsedMessage>(MessageParser.Parse(Encoding.UTF8.GetBytes(message.AccountId), message.Body));

        // numeric(18,2): 16 digits before the point, so the largest storable amount is 9,999,999,999,999,999.99.
        Assert.True(parsed.Transaction.Amount > 9_999_999_999_999_999.99m);
        Assert.Equal(BrokenMessageCatalog.OverflowAmount, parsed.Transaction.Amount);
        Assert.Equal(DeadLetterReasons.ProcessingFailed, BrokenMessageNames.ExpectedReason(BrokenMessageNames.BrokenOverflow));
    }

    [Fact]
    public void BrokenJson_IsAPrefixOfAValidMessage()
    {
        var body = Encoding.UTF8.GetString(Build(BrokenMessageNames.BrokenJson).Body);

        Assert.StartsWith("{\"schemaVersion\":1,", body, StringComparison.Ordinal);
        Assert.DoesNotContain("counterpartyCountry", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectedReason_UnknownName_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BrokenMessageNames.ExpectedReason(ScenarioNames.LargeCash));
}
