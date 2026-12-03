namespace TxnWatch.Contracts;

/// <summary>
/// The generator's deliberately broken messages (demo <c>broken-*</c>), carried in the
/// <see cref="MessageHeaders.DemoScenario"/> header like the AML scenarios. Kept apart from <see cref="ScenarioNames"/>:
/// those are transactions the rules judge, these never reach the rules.
/// </summary>
public static class BrokenMessageNames
{
    /// <summary>Truncated JSON: <see cref="DeadLetterReasons.DeserializationFailed"/>.</summary>
    public const string BrokenJson = "broken-json";

    /// <summary>A v1 body with <c>schemaVersion: 99</c>: <see cref="DeadLetterReasons.UnsupportedSchemaVersion"/>.</summary>
    public const string BrokenSchemaVersion = "broken-schema-version";

    /// <summary>Valid v1 JSON with a negative amount: <see cref="DeadLetterReasons.ValidationFailed"/>.</summary>
    public const string BrokenAmount = "broken-amount";

    /// <summary>
    /// Valid for the contract and the Domain, but too large for <c>numeric(18,2)</c>: the database refuses it on every
    /// attempt, so it ends as <see cref="DeadLetterReasons.ProcessingFailed"/>.
    /// </summary>
    public const string BrokenOverflow = "broken-overflow";

    public static IReadOnlyList<string> All { get; } = [BrokenJson, BrokenSchemaVersion, BrokenAmount, BrokenOverflow];

    /// <summary>The DLQ reason each broken message must end up with.</summary>
    public static string ExpectedReason(string name) => name switch
    {
        BrokenJson => DeadLetterReasons.DeserializationFailed,
        BrokenSchemaVersion => DeadLetterReasons.UnsupportedSchemaVersion,
        BrokenAmount => DeadLetterReasons.ValidationFailed,
        BrokenOverflow => DeadLetterReasons.ProcessingFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a broken-message name."),
    };
}
