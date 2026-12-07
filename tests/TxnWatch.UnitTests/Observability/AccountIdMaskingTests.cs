using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using TxnWatch.Generator.Traffic;
using TxnWatch.Monitor.Processing;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

public class AccountIdMaskingTests
{
    private const string RawId = "ACC-000042";
    private const string Masked = "****0042";

    private static string TextOf(LogEventPropertyValue value) => Assert.IsType<ScalarValue>(value).Value as string ?? string.Empty;

    [Theory]
    [InlineData("ACC-000042", "****0042")]
    [InlineData("DEMO-0A1B2C3D4E", "****3D4E")]
    [InlineData("12345", "****2345")]
    [InlineData("1234", "****")]
    [InlineData("", "****")]
    public void MaskValue_KeepsOnlyTheLastFourCharacters(string id, string expected) =>
        Assert.Equal(expected, AccountIdMasking.MaskValue(id));

    [Fact]
    public void MaskProperty_ScalarNamedAccountId_IsMasked() =>
        Assert.Equal(Masked, TextOf(AccountIdMasking.MaskProperty("AccountId", new ScalarValue(RawId))));

    [Fact]
    public void MaskProperty_NonStringScalarNamedAccountId_IsMaskedToo() =>
        Assert.Equal("****2345", TextOf(AccountIdMasking.MaskProperty("AccountId", new ScalarValue(12345))));

    [Theory]
    [InlineData("accountId")]
    [InlineData("ACCOUNTID")]
    public void MaskProperty_TheNameInAnyCase_MasksByName_EvenAValueWithNoKnownFormat(string name) =>
        Assert.Equal("****1234", TextOf(AccountIdMasking.MaskProperty(name, new ScalarValue("CUST-991234"))));

    [Fact]
    public void MaskProperty_NullAccountId_StaysTheSameInstance()
    {
        var value = new ScalarValue(null);

        Assert.Same(value, AccountIdMasking.MaskProperty("AccountId", value));
    }

    [Fact]
    public void MaskProperty_AccountIdInsideAStructure_IsMasked()
    {
        var structure = new StructureValue(
        [
            new LogEventProperty("Amount", new ScalarValue(10m)),
            new LogEventProperty("AccountId", new ScalarValue(RawId)),
        ]);

        var result = Assert.IsType<StructureValue>(AccountIdMasking.MaskProperty("Transaction", structure));

        Assert.Equal(Masked, TextOf(result.Properties.Single(p => p.Name == "AccountId").Value));
        Assert.Equal(10m, ((ScalarValue)result.Properties.Single(p => p.Name == "Amount").Value).Value);
    }

    [Fact]
    public void MaskProperty_AccountIdDeepInsideNestedStructures_IsMasked()
    {
        var inner = new StructureValue([new LogEventProperty("AccountId", new ScalarValue(RawId))]);
        var outer = new StructureValue([new LogEventProperty("Payee", new SequenceValue([inner]))]);

        var result = AccountIdMasking.MaskProperty("Transfer", outer);

        var maskedInner = (StructureValue)((SequenceValue)((StructureValue)result).Properties[0].Value).Elements[0];
        Assert.Equal(Masked, TextOf(maskedInner.Properties[0].Value));
    }

    [Fact]
    public void MaskProperty_AccountIdValueInsideADictionary_IsMasked()
    {
        var dictionary = new DictionaryValue(
        [
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("AccountId"), new ScalarValue(RawId)),
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("Branch"), new ScalarValue("Main")),
        ]);

        var result = Assert.IsType<DictionaryValue>(AccountIdMasking.MaskProperty("Context", dictionary));

        Assert.Equal(Masked, TextOf(result.Elements[new ScalarValue("AccountId")]));
        Assert.Equal("Main", TextOf(result.Elements[new ScalarValue("Branch")]));
    }

    [Fact]
    public void MaskProperty_AccountIdShapedDictionaryKey_IsMaskedBySafetyNet()
    {
        var dictionary = new DictionaryValue(
        [
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue(RawId), new ScalarValue(3)),
        ]);

        var result = Assert.IsType<DictionaryValue>(AccountIdMasking.MaskProperty("CountsByAccount", dictionary));

        Assert.Equal(Masked, Assert.Single(result.Elements).Key.Value);
    }

    [Fact]
    public void MaskProperty_SequenceNamedAccountId_MasksEveryElement()
    {
        var sequence = new SequenceValue([new ScalarValue("ACC-000042"), new ScalarValue("ACC-000077")]);

        var result = Assert.IsType<SequenceValue>(AccountIdMasking.MaskProperty("AccountId", sequence));

        Assert.Equal(["****0042", "****0077"], result.Elements.Select(TextOf));
    }

    [Fact]
    public void MaskProperty_SequenceOfAccountIdShapedStringsUnderAnotherName_IsMaskedBySafetyNet()
    {
        var sequence = new SequenceValue([new ScalarValue("ACC-000042"), new ScalarValue("fine")]);

        var result = Assert.IsType<SequenceValue>(AccountIdMasking.MaskProperty("Related", sequence));

        Assert.Equal(["****0042", "fine"], result.Elements.Select(TextOf));
    }

    [Fact]
    public void MaskProperty_RawIdInANonAccountProperty_IsMaskedByThePatternSafetyNet()
    {
        var result = AccountIdMasking.MaskProperty("Error", new ScalarValue($"Key 'X' differs from accountId '{RawId}'"));

        Assert.Equal("Key 'X' differs from accountId '****0042'", TextOf(result));
    }

    [Fact]
    public void MaskProperty_NothingToMask_ReturnsTheSameInstanceAtEveryLevel()
    {
        var scalar = new ScalarValue("nothing secret");
        var number = new ScalarValue(42);
        var structure = new StructureValue([new LogEventProperty("Reason", scalar), new LogEventProperty("Count", number)]);
        var sequence = new SequenceValue([scalar, structure]);
        var dictionary = new DictionaryValue([new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("k"), sequence)]);

        Assert.Same(scalar, AccountIdMasking.MaskProperty("Reason", scalar));
        Assert.Same(number, AccountIdMasking.MaskProperty("Count", number));
        Assert.Same(structure, AccountIdMasking.MaskProperty("S", structure));
        Assert.Same(sequence, AccountIdMasking.MaskProperty("Q", sequence));
        Assert.Same(dictionary, AccountIdMasking.MaskProperty("D", dictionary));
    }

    [Fact]
    public void MaskProperty_OnlyTheChangedBranchIsRebuilt()
    {
        var untouched = new StructureValue([new LogEventProperty("Amount", new ScalarValue(1))]);
        var touched = new StructureValue([new LogEventProperty("AccountId", new ScalarValue(RawId))]);
        var root = new StructureValue([new LogEventProperty("A", untouched), new LogEventProperty("B", touched)]);

        var result = (StructureValue)AccountIdMasking.MaskProperty("Root", root);

        Assert.NotSame(root, result);
        Assert.Same(untouched, result.Properties[0].Value);
        Assert.NotSame(touched, result.Properties[1].Value);
    }

    [Fact]
    public void MaskText_MasksEveryIdInFreeText() =>
        Assert.Equal("a ****0042 b ****0077 c", AccountIdMasking.MaskText("a ACC-000042 b ACC-000077 c"));

    public static TheoryData<string> GeneratedIds()
    {
        var ids = new TheoryData<string>();
        foreach (var number in new[] { 0, 1, 42, 999_999, 1_000_000 })
        {
            ids.Add(ScenarioAccountIds.Normal(number));
        }

        for (var i = 0; i < 20; i++)
        {
            ids.Add(ScenarioAccountIds.NewDemo());
            ids.Add(ScenarioAccountIds.NewInjected());
        }

        return ids;
    }

    [Theory]
    [MemberData(nameof(GeneratedIds))]
    public void EveryAccountIdFormatTheGeneratorIssues_MatchesThePatternAndMasksToLastFour(string id)
    {
        var match = System.Text.RegularExpressions.Regex.Match(id, "^(" + AccountIdMasking.Pattern + ")$");

        Assert.True(match.Success, $"'{id}' is not matched by AccountIdMasking.Pattern: a new id format would be logged unmasked");
        Assert.Equal("****" + id[^4..], AccountIdMasking.MaskText(id));
        Assert.DoesNotContain(id, AccountIdMasking.MaskText($"account {id} flagged"), StringComparison.Ordinal);
    }

    [Fact]
    public void Enricher_MasksEventPropertiesInPlace_AndLeavesOthersAlone()
    {
        using var pipeline = new MelPipeline();

        pipeline.Write(LogLevel.Information, "Delivered for {AccountId} count {Count}", RawId, 7);

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Equal(Masked, TextOf(logEvent.Properties["AccountId"]));
        Assert.Equal(7, ((ScalarValue)logEvent.Properties["Count"]).Value);
    }

    [Fact]
    public void G8_ScopeAccountId_IsMaskedThroughTheRealMelPipeline()
    {
        using var pipeline = new MelPipeline();

        using (pipeline.Logger.BeginScope(MessageLogScope.Create(2, 17, RawId, Guid.Parse("7d0c5a4e-0b0a-4f55-9c47-5c8f0a3f2e11"), "4bf92f3577b34da6a3ce929d0e0e4736")))
        {
            pipeline.Write(LogLevel.Information, "Processed: {AlertCount} alerts", 0);
        }

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Equal(Masked, TextOf(logEvent.Properties["AccountId"]));
        Assert.DoesNotContain(RawId, TextOf(logEvent.Properties["MessageContext"]), StringComparison.Ordinal);
        Assert.Contains(Masked, TextOf(logEvent.Properties["MessageContext"]), StringComparison.Ordinal);
        Assert.DoesNotContain(RawId, logEvent.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.All(logEvent.Properties.Values, v => Assert.DoesNotContain(RawId, v.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void G8_MessageAndScopeBothCarryTheAccountId_BothAreMasked()
    {
        using var pipeline = new MelPipeline();

        using (pipeline.Logger.BeginScope(MessageLogScope.Create(0, 1, RawId, null, null)))
        {
            pipeline.Write(LogLevel.Warning, "Injected scenario on {AccountId}", RawId);
            pipeline.Write(LogLevel.Warning, "Account {AccountId} flagged", "ACC-000077");
        }

        Assert.Equal(2, pipeline.Sink.Events.Count);
        Assert.All(pipeline.Sink.Events, e =>
        {
            Assert.StartsWith("****", TextOf(e.Properties["AccountId"]), StringComparison.Ordinal);
            Assert.DoesNotContain("ACC-0000", e.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.DoesNotContain("ACC-0000", TextOf(e.Properties["MessageContext"]), StringComparison.Ordinal);
        });
        Assert.Equal("Injected scenario on \"****0042\"", pipeline.Sink.Events[0].RenderMessage(CultureInfo.InvariantCulture));
        Assert.Equal("Account \"****0077\" flagged", pipeline.Sink.Events[1].RenderMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void G8_WithoutTheEnricher_TheRawIdWouldLeak_SoTheTestsAboveProveSomething()
    {
        using var pipeline = new MelPipeline(withMasking: false);

        using (pipeline.Logger.BeginScope(MessageLogScope.Create(0, 1, RawId, null, null)))
        {
            pipeline.Write(LogLevel.Information, "Seen {AccountId}", RawId);
        }

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Contains(RawId, logEvent.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void AccountIdInAFreeTextProperty_IsMaskedInTheRenderedMessageToo()
    {
        using var pipeline = new MelPipeline();

        pipeline.Write(LogLevel.Error, "Failed for {AccountId}: {Error}", RawId, $"locked {RawId}");

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Equal("Failed for \"****0042\": \"locked ****0042\"", logEvent.RenderMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ActivityIsNotNeededForMasking()
    {
        Assert.Null(Activity.Current);
        using var pipeline = new MelPipeline();

        pipeline.Write(LogLevel.Information, "{AccountId}", RawId);

        Assert.Equal(Masked, TextOf(Assert.Single(pipeline.Sink.Events).Properties["AccountId"]));
    }
}
