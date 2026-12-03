namespace TxnWatch.Contracts;

/// <summary>
/// Headers the monitor adds when it moves a message to <see cref="Topics.TransactionsDeadLetter"/>. The original
/// key, value and headers are kept byte for byte; these come on top, so whoever investigates (or a future replay
/// tool) knows what failed, why, and where the message came from.
/// </summary>
public static class DeadLetterHeaders
{
    /// <summary>One of <see cref="DeadLetterReasons"/>.</summary>
    public const string ErrorType = "x-dlq-error-type";

    /// <summary>Human-readable reason, at most 1,000 characters.</summary>
    public const string ErrorMessage = "x-dlq-error-message";

    /// <summary>The .NET exception type behind the failure, or empty when the rejection wasn't an exception.</summary>
    public const string ExceptionType = "x-dlq-exception-type";

    public const string OriginalTopic = "x-dlq-original-topic";

    public const string OriginalPartition = "x-dlq-original-partition";

    public const string OriginalOffset = "x-dlq-original-offset";

    /// <summary>How many times processing was tried before giving up (1 for messages that can't even be parsed).</summary>
    public const string Attempts = "x-dlq-attempts";

    /// <summary>UTC, ISO 8601 round-trip format.</summary>
    public const string FailedAt = "x-dlq-failed-at";

    /// <summary>The consumer group that gave up on the message.</summary>
    public const string ConsumerGroup = "x-dlq-consumer-group";

    public static IReadOnlyList<string> All { get; } =
    [
        ErrorType, ErrorMessage, ExceptionType, OriginalTopic, OriginalPartition, OriginalOffset, Attempts, FailedAt, ConsumerGroup,
    ];
}
