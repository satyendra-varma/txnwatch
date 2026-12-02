using System.Text;
using System.Text.Json;
using TxnWatch.Contracts;

namespace TxnWatch.UnitTests.Contracts;

/// <summary>
/// The wire contract, pinned. The golden file holds the exact bytes a v1 message has on the topic.
/// If a golden test fails, the wire format changed:
///   - adding an optional field: update the golden file (old readers ignore unknown fields);
///   - renaming/removing/retyping a field or an enum name: that's breaking. Bump schemaVersion instead.
/// Never "fix" this test by regenerating the file without deciding which of the two it is.
/// </summary>
public sealed class TransactionEventContractTests
{
    private static readonly string GoldenPath =
        Path.Combine(AppContext.BaseDirectory, "Contracts", "golden", "transaction-event-v1.json");

    private static readonly TransactionEvent Fixed = new()
    {
        SchemaVersion = 1,
        TransactionId = Guid.Parse("0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b"),
        AccountId = "ACC-000042",
        OccurredAt = new DateTimeOffset(2026, 3, 15, 14, 30, 5, 123, TimeSpan.Zero),
        Amount = 9999.99m,
        Currency = "CAD",
        Type = TransactionEventType.CashDeposit,
        Channel = TransactionEventChannel.Atm,
        CounterpartyCountry = "CA",
    };

    [Fact]
    public void Serialize_FixedEvent_MatchesGoldenFileByteForByte()
    {
        var golden = File.ReadAllText(GoldenPath, Encoding.UTF8).TrimEnd('\r', '\n');

        var actual = Encoding.UTF8.GetString(TransactionEventJson.Serialize(Fixed));

        Assert.Equal(golden, actual);
    }

    [Fact]
    public void Deserialize_GoldenFile_ReturnsFixedEvent()
    {
        // Messages already on the topic must stay readable by every future v1 reader.
        var actual = TransactionEventJson.Deserialize(File.ReadAllBytes(GoldenPath));

        Assert.Equal(Fixed, actual);
    }

    [Fact]
    public void Serialize_Amount_IsJsonNumberWithExactDecimalDigits()
    {
        var json = Serialize(Fixed with { Amount = 0.1m + 0.2m });

        Assert.Contains("\"amount\":0.3,", json, StringComparison.Ordinal); // a double would give 0.30000000000000004
    }

    [Theory]
    [InlineData(12_345_678_901_234.56)]
    [InlineData(0.01)]
    [InlineData(10_000.00)]
    public void RoundTrip_Amount_KeepsEveryDigitAndTheScale(decimal amount)
    {
        var back = TransactionEventJson.Deserialize(TransactionEventJson.Serialize(Fixed with { Amount = amount }));

        Assert.Equal(amount, back.Amount);
        Assert.Equal(amount.Scale, back.Amount.Scale);
    }

    [Fact]
    public void Deserialize_UnknownExtraField_IsIgnored()
    {
        // Tolerant reader: a producer may add an optional field without breaking v1 consumers.
        var json = Golden().Replace("\"counterpartyCountry\":\"CA\"", "\"counterpartyCountry\":\"CA\",\"merchantCategory\":\"5411\"", StringComparison.Ordinal);

        Assert.Equal(Fixed, Deserialize(json));
    }

    [Fact]
    public void Deserialize_ExplicitOffset_IsNormalizedToUtc()
    {
        var json = Golden().Replace("2026-03-15T14:30:05.123Z", "2026-03-15T16:30:05.123+02:00", StringComparison.Ordinal);

        var actual = Deserialize(json);

        Assert.Equal(TimeSpan.Zero, actual.OccurredAt.Offset);
        Assert.Equal(Fixed.OccurredAt, actual.OccurredAt);
    }

    [Theory]
    [InlineData("timestamp without offset", "\"2026-03-15T14:30:05.123Z\"", "\"2026-03-15T14:30:05.123\"")]
    [InlineData("enum as integer", "\"CashDeposit\"", "0")]
    [InlineData("unknown enum name", "\"CashDeposit\"", "\"Crypto\"")]
    [InlineData("amount as string", "9999.99", "\"9999.99\"")]
    [InlineData("null account", "\"ACC-000042\"", "null")]
    [InlineData("missing amount", "\"amount\":9999.99,", "")]
    [InlineData("missing schemaVersion", "\"schemaVersion\":1,", "")]
    [InlineData("unsupported schemaVersion", "\"schemaVersion\":1,", "\"schemaVersion\":2,")]
    public void Deserialize_InvalidMessage_Throws(string because, string find, string replace)
    {
        var json = Golden().Replace(find, replace, StringComparison.Ordinal);
        Assert.True(json != Golden(), $"Test setup for '{because}' didn't change the JSON.");

        Assert.Throws<JsonException>(() => Deserialize(json));
    }

    private static string Golden() => File.ReadAllText(GoldenPath, Encoding.UTF8).TrimEnd('\r', '\n');

    private static string Serialize(TransactionEvent value) => Encoding.UTF8.GetString(TransactionEventJson.Serialize(value));

    private static TransactionEvent Deserialize(string json) => TransactionEventJson.Deserialize(Encoding.UTF8.GetBytes(json));
}
