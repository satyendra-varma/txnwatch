using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>
/// Wire contract for one transaction on the <c>transactions</c> topic, schema version 1.
/// <para>
/// Compatibility rules: adding an optional field is non-breaking (readers ignore unknown fields).
/// Renaming, removing, retyping a field, or changing an enum's wire name is breaking and needs
/// schemaVersion 2. The golden-file test fails on any change to the serialized bytes.
/// </para>
/// </summary>
public sealed record TransactionEvent
{
    public const int CurrentSchemaVersion = 1;

    public required int SchemaVersion { get; init; }

    /// <summary>UUIDv7: time-ordered, so it indexes well as a database key.</summary>
    public required Guid TransactionId { get; init; }

    /// <summary>Also the Kafka message key.</summary>
    public required string AccountId { get; init; }

    /// <summary>Event time in UTC, serialized with a <c>Z</c> suffix.</summary>
    [JsonConverter(typeof(UtcDateTimeOffsetConverter))]
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>A JSON number read and written as <see cref="decimal"/>; never a double.</summary>
    public required decimal Amount { get; init; }

    /// <summary>ISO 4217, e.g. CAD.</summary>
    public required string Currency { get; init; }

    public required TransactionEventType Type { get; init; }

    public required TransactionEventChannel Channel { get; init; }

    /// <summary>ISO 3166-1 alpha-2, e.g. CA.</summary>
    public required string CounterpartyCountry { get; init; }
}
