using System.Globalization;
using Confluent.Kafka;
using TxnWatch.Contracts;
using TxnWatch.Kafka;

namespace TxnWatch.Monitor.Processing;

/// <summary>Why a message is being dead-lettered.</summary>
/// <param name="Reason">One of <see cref="DeadLetterReasons"/>.</param>
/// <param name="Attempts">Processing attempts made (1 when the message couldn't even be parsed).</param>
internal sealed record DeadLetter(string Reason, string ErrorMessage, string? ExceptionType, int Attempts);

/// <summary>Builds the dead-letter record: the original bytes untouched, the x-dlq-* headers added.</summary>
internal static class DeadLetterMessage
{
    public const int MaxErrorMessageLength = 1_000;

    public static Message<byte[], byte[]> Create(
        ConsumeResult<byte[], byte[]> failed, DeadLetter letter, string consumerGroup, DateTimeOffset failedAt)
    {
        ArgumentNullException.ThrowIfNull(failed);

        return new Message<byte[], byte[]>
        {
            Key = failed.Message.Key,
            Value = failed.Message.Value,
            Headers = BuildHeaders(failed.Message.Headers, failed.Topic, failed.Partition.Value, failed.Offset.Value, letter, consumerGroup, failedAt),

            // Timestamp left unset: the DLQ record's CreateTime is when it failed, so the 14-day retention counts from then.
        };
    }

    public static Headers BuildHeaders(
        Headers? original, string topic, int partition, long offset, DeadLetter letter, string consumerGroup, DateTimeOffset failedAt)
    {
        ArgumentNullException.ThrowIfNull(letter);

        // Original headers first, byte for byte and in order (traceparent, x-demo-scenario, ...).
        var headers = new Headers();
        foreach (var header in original ?? [])
        {
            headers.Add(header.Key, header.GetValueBytes());
        }

        var message = letter.ErrorMessage.Length <= MaxErrorMessageLength
            ? letter.ErrorMessage
            : letter.ErrorMessage[..(MaxErrorMessageLength - 1)] + "…";

        return headers
            .AddString(DeadLetterHeaders.ErrorType, letter.Reason)
            .AddString(DeadLetterHeaders.ErrorMessage, message)
            .AddString(DeadLetterHeaders.ExceptionType, letter.ExceptionType ?? string.Empty)
            .AddString(DeadLetterHeaders.OriginalTopic, topic)
            .AddString(DeadLetterHeaders.OriginalPartition, partition.ToString(CultureInfo.InvariantCulture))
            .AddString(DeadLetterHeaders.OriginalOffset, offset.ToString(CultureInfo.InvariantCulture))
            .AddString(DeadLetterHeaders.Attempts, letter.Attempts.ToString(CultureInfo.InvariantCulture))
            .AddString(DeadLetterHeaders.FailedAt, failedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))
            .AddString(DeadLetterHeaders.ConsumerGroup, consumerGroup);
    }
}
