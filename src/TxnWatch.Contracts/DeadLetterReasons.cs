namespace TxnWatch.Contracts;

/// <summary>Values of <see cref="DeadLetterHeaders.ErrorType"/>: why a message was dead-lettered.</summary>
public static class DeadLetterReasons
{
    /// <summary>No body, not JSON, or JSON that doesn't fit the v1 contract (missing field, wrong type, bad enum name).</summary>
    public const string DeserializationFailed = "DeserializationFailed";

    /// <summary>A schemaVersion this reader doesn't know: a newer producer, not a corrupt message.</summary>
    public const string UnsupportedSchemaVersion = "UnsupportedSchemaVersion";

    /// <summary>
    /// Well-formed, but breaks a domain rule (e.g. a negative amount), has a key that isn't its accountId, or reuses
    /// a TransactionId that was already processed with different content.
    /// </summary>
    public const string ValidationFailed = "ValidationFailed";

    /// <summary>Valid, but processing kept failing (e.g. the database rejected the data) after every attempt.</summary>
    public const string ProcessingFailed = "ProcessingFailed";

    public static IReadOnlyList<string> All { get; } =
        [DeserializationFailed, UnsupportedSchemaVersion, ValidationFailed, ProcessingFailed];
}
