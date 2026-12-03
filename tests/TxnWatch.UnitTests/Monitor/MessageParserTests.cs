using System.Globalization;
using System.Text;
using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>The classification table: which raw message ends up where, and why.</summary>
public class MessageParserTests
{
    private const string Account = "ACC-000042";

    private static readonly byte[] Key = Encoding.UTF8.GetBytes(Account);

    private const string ValidJson = """
        {"schemaVersion":1,"transactionId":"0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b","accountId":"ACC-000042","occurredAt":"2026-03-15T14:30:05.123Z","amount":9999.99,"currency":"CAD","type":"CashDeposit","channel":"ATM","counterpartyCountry":"CA"}
        """;

    [Fact]
    public void Parse_ValidMessage_ReturnsTheDomainTransaction()
    {
        var result = MessageParser.Parse(Key, Encoding.UTF8.GetBytes(ValidJson));

        var parsed = Assert.IsType<ParsedMessage>(result);
        var t = parsed.Transaction;
        Assert.Equal(Guid.Parse("0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b"), t.TransactionId);
        Assert.Equal(Account, t.AccountId);
        Assert.Equal(new DateTimeOffset(2026, 3, 15, 14, 30, 5, 123, TimeSpan.Zero), t.OccurredAt);
        Assert.Equal(9999.99m, t.Amount);
        Assert.Equal("CAD", t.Currency);
        Assert.Equal(TransactionType.CashDeposit, t.Type);
        Assert.Equal(Channel.Atm, t.Channel);
        Assert.Equal("CA", t.CounterpartyCountry);
    }

    [Fact]
    public void Parse_GeneratorOutput_RoundTrips()
    {
        var tx = new Transaction(Guid.CreateVersion7(), Account, new DateTimeOffset(2026, 3, 15, 14, 30, 5, TimeSpan.Zero).AddTicks(1234567),
            12.34m, "CAD", TransactionType.Wire, Channel.Online, "IR");
        var bytes = TransactionEventJson.Serialize(TxnWatch.Generator.Kafka.TransactionEventMapper.ToEvent(tx));

        var parsed = Assert.IsType<ParsedMessage>(MessageParser.Parse(Key, bytes));

        Assert.Equal(tx, parsed.Transaction);
    }

    public static TheoryData<string, string> Classified() => new()
    {
        // Body unreadable
        { "", DeadLetterReasons.DeserializationFailed },
        { ValidJson[..60], DeadLetterReasons.DeserializationFailed }, // the broken-json demo: truncated
        { "null", DeadLetterReasons.DeserializationFailed },
        { "[]", DeadLetterReasons.DeserializationFailed },
        { ValidJson.Replace("\"type\":\"CashDeposit\"", "\"type\":\"Barter\"", StringComparison.Ordinal), DeadLetterReasons.DeserializationFailed },
        { ValidJson.Replace(",\"currency\":\"CAD\"", "", StringComparison.Ordinal), DeadLetterReasons.DeserializationFailed }, // required field missing
        { ValidJson.Replace("\"amount\":9999.99", "\"amount\":\"9999.99\"", StringComparison.Ordinal), DeadLetterReasons.DeserializationFailed },
        { ValidJson.Replace(".123Z", ".123", StringComparison.Ordinal), DeadLetterReasons.DeserializationFailed }, // no offset

        // A version this reader doesn't speak, whatever the rest looks like
        { ValidJson.Replace("\"schemaVersion\":1", "\"schemaVersion\":99", StringComparison.Ordinal), DeadLetterReasons.UnsupportedSchemaVersion },
        { """{"schemaVersion":2,"txn":{"id":"renamed"}}""", DeadLetterReasons.UnsupportedSchemaVersion },
        { """{"schemaVersion":0}""", DeadLetterReasons.UnsupportedSchemaVersion },

        // Readable, but breaks a domain invariant
        { ValidJson.Replace("\"amount\":9999.99", "\"amount\":-50.00", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed }, // broken-amount
        { ValidJson.Replace("\"amount\":9999.99", "\"amount\":0", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed },
        { ValidJson.Replace("\"amount\":9999.99", "\"amount\":9999.995", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed }, // numeric(18,2) would store 10000.00
        { ValidJson.Replace("\"currency\":\"CAD\"", "\"currency\":\"cad\"", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed },
        { ValidJson.Replace("\"counterpartyCountry\":\"CA\"", "\"counterpartyCountry\":\"CAN\"", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed },
        { ValidJson.Replace("0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b", "00000000-0000-0000-0000-000000000000", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed },
        { ValidJson.Replace("\"accountId\":\"ACC-000042\"", "\"accountId\":\" \"", StringComparison.Ordinal), DeadLetterReasons.ValidationFailed },
    };

    [Theory]
    [MemberData(nameof(Classified))]
    public void Parse_BadMessage_IsRejectedWithItsReason(string json, string expectedReason)
    {
        var result = MessageParser.Parse(Key, Encoding.UTF8.GetBytes(json));

        var rejected = Assert.IsType<RejectedMessage>(result);
        Assert.Equal(expectedReason, rejected.Reason);
        Assert.False(string.IsNullOrWhiteSpace(rejected.Message));
    }

    [Fact]
    public void Parse_NullBody_IsDeserializationFailed()
    {
        var rejected = Assert.IsType<RejectedMessage>(MessageParser.Parse(Key, null));

        Assert.Equal(DeadLetterReasons.DeserializationFailed, rejected.Reason);
    }

    [Fact]
    public void Parse_KeyDiffersFromAccountId_IsValidationFailed()
    {
        var rejected = Assert.IsType<RejectedMessage>(MessageParser.Parse(Encoding.UTF8.GetBytes("ACC-999999"), Encoding.UTF8.GetBytes(ValidJson)));

        Assert.Equal(DeadLetterReasons.ValidationFailed, rejected.Reason);
        Assert.Contains("ACC-999999", rejected.Message, StringComparison.Ordinal);
        Assert.Contains(Account, rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_NoKey_IsValidationFailed()
    {
        var rejected = Assert.IsType<RejectedMessage>(MessageParser.Parse(null, Encoding.UTF8.GetBytes(ValidJson)));

        Assert.Equal(DeadLetterReasons.ValidationFailed, rejected.Reason);
        Assert.Contains("no key", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TruncatedJson_NamesTheExceptionType()
    {
        var rejected = Assert.IsType<RejectedMessage>(MessageParser.Parse(Key, Encoding.UTF8.GetBytes(ValidJson[..60])));

        Assert.Equal("System.Text.Json.JsonException", rejected.ExceptionType);
    }

    [Fact]
    public void Parse_AmountWithMoreThanTwoDecimals_SaysWhyItIsNotRounded()
    {
        var json = ValidJson.Replace("\"amount\":9999.99", "\"amount\":9999.995", StringComparison.Ordinal);

        var rejected = Assert.IsType<RejectedMessage>(MessageParser.Parse(Key, Encoding.UTF8.GetBytes(json)));

        Assert.Equal(DeadLetterReasons.ValidationFailed, rejected.Reason);
        Assert.Contains("9999.995", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("numeric(18,2)", rejected.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("9999.990", "9999.99")] // trailing zeros: by value it has two decimals
    [InlineData("50.5", "50.5")]
    [InlineData("7", "7")]
    public void Parse_AmountWithAtMostTwoDecimalsByValue_IsAccepted(string amount, string expected)
    {
        var json = ValidJson.Replace("\"amount\":9999.99", $"\"amount\":{amount}", StringComparison.Ordinal);

        var parsed = Assert.IsType<ParsedMessage>(MessageParser.Parse(Key, Encoding.UTF8.GetBytes(json)));

        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), parsed.Transaction.Amount);
    }

    [Fact]
    public void Parse_AmountTooLargeForTheDatabase_PassesParsing()
    {
        // The broken-overflow demo: fine for the contract and the Domain; only numeric(18,2) refuses it later.
        var json = ValidJson.Replace("\"amount\":9999.99", "\"amount\":99999999999999999.99", StringComparison.Ordinal);

        var parsed = Assert.IsType<ParsedMessage>(MessageParser.Parse(Key, Encoding.UTF8.GetBytes(json)));

        Assert.Equal(99_999_999_999_999_999.99m, parsed.Transaction.Amount);
    }
}
