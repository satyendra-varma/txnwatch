using System.Text;
using TxnWatch.Contracts;

namespace TxnWatch.UnitTests.Contracts;

/// <summary>The schemaVersion peek runs before full deserialization, so "unsupported version" and "bad JSON" stay apart.</summary>
public class SchemaVersionPeekTests
{
    private const string V1 = """
        {"schemaVersion":1,"transactionId":"0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b","accountId":"ACC-000042","occurredAt":"2026-03-15T14:30:05.123Z","amount":9999.99,"currency":"CAD","type":"CashDeposit","channel":"ATM","counterpartyCountry":"CA"}
        """;

    [Theory]
    [InlineData(V1, 1)]
    [InlineData("""{"schemaVersion":99,"anything":"else"}""", 99)]
    [InlineData("""{"txn":{"id":"x"},"schemaVersion":2}""", 2)] // a renamed v2 shape: the version is still found
    [InlineData("""{"meta":{"schemaVersion":5},"schemaVersion":3}""", 3)] // nested property of the same name is skipped
    [InlineData("""{"schemaVersion":1,"amount":""", 1)] // truncated after the version: the full parse reports the rest
    public void TryReadSchemaVersion_TopLevelNumber_ReturnsIt(string json, int expected)
    {
        Assert.True(TransactionEventJson.TryReadSchemaVersion(Encoding.UTF8.GetBytes(json), out var version));
        Assert.Equal(expected, version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1,2,3]")]
    [InlineData("\"schemaVersion\"")]
    [InlineData("""{"meta":{"schemaVersion":5}}""")] // only nested
    [InlineData("""{"schemaVersion":"1"}""")] // a string is not a version
    [InlineData("""{"schemaVersion":1.5}""")]
    [InlineData("""{"accountId":"ACC""")] // truncated before the version
    [InlineData("{not json")]
    public void TryReadSchemaVersion_NoTopLevelNumber_ReturnsFalse(string json)
    {
        Assert.False(TransactionEventJson.TryReadSchemaVersion(Encoding.UTF8.GetBytes(json), out var version));
        Assert.Equal(0, version);
    }
}
