using System.Diagnostics.CodeAnalysis;
using TxnWatch.Contracts;

namespace TxnWatch.Generator.Traffic;

/// <summary>One broken message, ready to produce as raw bytes.</summary>
internal sealed record BrokenMessage(string Name, string AccountId, Guid TransactionId, byte[] Body);

internal sealed record BrokenMessageDefinition(string Name, string Shape, string Expectation, Func<TransactionEvent, byte[]> Corrupt)
{
    public string ExpectedReason => BrokenMessageNames.ExpectedReason(Name);

    /// <summary>A fresh DEMO- account and a normal v1 event, then this definition's damage.</summary>
    public BrokenMessage Build(string accountId, DateTimeOffset now, string currency)
    {
        var valid = new TransactionEvent
        {
            SchemaVersion = TransactionEvent.CurrentSchemaVersion,
            TransactionId = Guid.CreateVersion7(now),
            AccountId = accountId,
            OccurredAt = now,
            Amount = 250.00m,
            Currency = currency,
            Type = TransactionEventType.Transfer,
            Channel = TransactionEventChannel.Online,
            CounterpartyCountry = "CA",
        };

        return new BrokenMessage(Name, accountId, valid.TransactionId, Corrupt(valid));
    }
}

/// <summary>
/// Messages the monitor must never process: one per dead-letter reason. Each is a v1 event damaged in one specific
/// way, so the DLQ headers in Kafka UI can be read against the cause.
/// </summary>
internal static class BrokenMessageCatalog
{
    /// <summary>Above numeric(18,2)'s maximum of 9,999,999,999,999,999.99, yet a perfectly good <see cref="decimal"/>.</summary>
    public const decimal OverflowAmount = 99_999_999_999_999_999.99m;

    public static IReadOnlyList<BrokenMessageDefinition> All { get; } =
    [
        new(BrokenMessageNames.BrokenJson,
            "a v1 transaction cut off halfway through its JSON",
            "DLQ as DeserializationFailed (1 attempt)",
            e =>
            {
                var bytes = TransactionEventJson.Serialize(e);
                return bytes[..(bytes.Length / 2)];
            }),
        new(BrokenMessageNames.BrokenSchemaVersion,
            "a well-formed transaction that says schemaVersion 99",
            "DLQ as UnsupportedSchemaVersion (1 attempt)",
            e => TransactionEventJson.Serialize(e with { SchemaVersion = 99 })),
        new(BrokenMessageNames.BrokenAmount,
            "valid v1 JSON with an amount of -250.00",
            "DLQ as ValidationFailed (1 attempt): the Domain refuses a non-positive amount",
            e => TransactionEventJson.Serialize(e with { Amount = -250.00m })),
        new(BrokenMessageNames.BrokenOverflow,
            "valid v1 JSON with an amount of 99,999,999,999,999,999.99",
            "DLQ as ProcessingFailed after 3 attempts: contract and Domain accept it, numeric(18,2) doesn't",
            e => TransactionEventJson.Serialize(e with { Amount = OverflowAmount })),
    ];

    public static bool TryGet(string name, [NotNullWhen(true)] out BrokenMessageDefinition? definition)
    {
        definition = All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));
        return definition is not null;
    }
}
