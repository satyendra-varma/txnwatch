using System.Diagnostics;
using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TxnWatch.Contracts;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Consumer;
using TxnWatch.Observability;

namespace TxnWatch.Monitor.Processing;

internal enum HandleStatus
{
    /// <summary>Committed to PostgreSQL. Record the offset.</summary>
    Processed,

    /// <summary>A redelivery the inbox recognised. Record the offset.</summary>
    AlreadyProcessed,

    /// <summary>Safely in the DLQ (broker acknowledged). Record the offset.</summary>
    DeadLettered,

    /// <summary>This message failed for a reason of its own and has attempts left: try it again now.</summary>
    RetryMessage,

    /// <summary>The environment is broken (database or DLQ unreachable): pause, hold the message, retry later.</summary>
    Outage,
}

internal readonly record struct HandleResult(HandleStatus Status, string? Error = null)
{
    /// <summary>True when the message is finished with and its offset may be recorded.</summary>
    public bool IsSettled => Status is HandleStatus.Processed or HandleStatus.AlreadyProcessed or HandleStatus.DeadLettered;
}

/// <summary>
/// One message, one attempt: parse, process, or dead-letter, and say what the consumer should do next.
/// Knows nothing about offsets, pausing or partitions; that is the consume loop's job.
/// Each attempt is a "process transactions" span (kind Consumer) whose parent is the producer's span from the
/// traceparent header, so its logs carry the generator's TraceId. Retries are sibling spans in the same trace.
/// </summary>
internal sealed class MessageHandler(
    TransactionProcessor processor,
    DeadLetterPublisher deadLetters,
    MonitorStats stats,
    IOptions<MonitorOptions> options,
    ILogger<MessageHandler> logger)
{
    private readonly int maxAttempts = options.Value.MaxProcessingAttempts;
    private readonly string deadLetterTopic = options.Value.DeadLetterTopic;
    private readonly string groupId = options.Value.GroupId;

    /// <param name="attempt">1-based; the consume loop counts attempts for this delivery of the message.</param>
    /// <exception cref="OperationCanceledException">Shutdown's grace period ran out: the message is not settled.</exception>
    public async Task<HandleResult> HandleAsync(ConsumeResult<byte[], byte[]> message, int attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var hasParent = TraceContext.TryExtract(message.Message.Headers, out var parent);
        using var activity = StartProcessActivity(message, parent);

        var parsed = MessageParser.Parse(message.Message.Key, message.Message.Value);
        var transaction = (parsed as ParsedMessage)?.Transaction;

        using var scope = logger.BeginScope(MessageLogScope.Create(
            message.Partition.Value, message.Offset.Value, transaction?.AccountId ?? KeyText(message.Message.Key), transaction?.TransactionId,
            activity?.TraceId.ToHexString()));

        if (!hasParent)
        {
            // A new root trace instead: its TraceId is still logged (and stored), it just starts here.
            logger.TraceContextMissing();
        }

        if (parsed is RejectedMessage rejected)
        {
            return await DeadLetterAsync(message, new DeadLetter(rejected.Reason, rejected.Message, rejected.ExceptionType, attempt), cancellationToken);
        }

        // Ground truth for the report only. The rules never see it.
        var source = new MessageSource(message.Partition.Value, message.Offset.Value,
            message.Message.Headers.GetLastString(MessageHeaders.DemoScenario), activity?.TraceId.ToHexString());

        ProcessResult result;
        try
        {
            result = await processor.ProcessAsync(transaction!, source, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Every failure is classified: outage (pause) or message failure (retry, then DLQ).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var error = ExceptionText.Describe(ex);
            activity?.SetStatus(ActivityStatusCode.Error, error);
            if (FailureClassifier.Classify(ex) == FailureKind.Outage)
            {
                return new HandleResult(HandleStatus.Outage, error);
            }

            if (attempt < maxAttempts)
            {
                logger.ProcessingFailed(attempt, maxAttempts, error);
                return new HandleResult(HandleStatus.RetryMessage, error);
            }

            var cause = ExceptionText.MostSpecific(ex);
            return await DeadLetterAsync(message, new DeadLetter(DeadLetterReasons.ProcessingFailed, cause.Message, cause.GetType().FullName, attempt), cancellationToken);
        }

        switch (result.Outcome)
        {
            case ProcessOutcome.Processed:
                stats.RecordProcessed(result.Alerts.Count);

                // Processed first, alerts last: a transaction's journey in Splunk ends with its AlertRaised lines.
                logger.TransactionProcessed(result.Alerts.Count);
                foreach (var alert in result.Alerts)
                {
                    logger.AlertRaised(alert.RuleId, alert.Reason);
                }

                return new HandleResult(HandleStatus.Processed);

            case ProcessOutcome.AlreadyProcessed:
                stats.RecordRedelivered();
                logger.AlreadyProcessed();
                return new HandleResult(HandleStatus.AlreadyProcessed);

            default:
                var conflict = result.ConflictReason ?? "TransactionId reused with different content.";
                logger.Conflict(conflict);
                return await DeadLetterAsync(message, new DeadLetter(DeadLetterReasons.ValidationFailed, conflict, null, attempt), cancellationToken);
        }
    }

    private async Task<HandleResult> DeadLetterAsync(ConsumeResult<byte[], byte[]> message, DeadLetter letter, CancellationToken cancellationToken)
    {
        TopicPartitionOffset written;
        try
        {
            written = await deadLetters.PublishAsync(message, letter, cancellationToken);
        }
        catch (KafkaException ex)
        {
            // Not acknowledged: the message must not be skipped. Treat it like a database outage.
            var error = $"Dead-letter publish to {deadLetterTopic} failed: {ex.Error.Code} {ex.Error.Reason}";
            Activity.Current?.SetStatus(ActivityStatusCode.Error, error);
            return new HandleResult(HandleStatus.Outage, error);
        }

        stats.RecordDeadLettered();
        Activity.Current?.SetStatus(ActivityStatusCode.Error, letter.Reason);
        logger.DeadLettered(letter.Reason, letter.Attempts, written.Topic, written.Partition.Value, written.Offset.Value, ExceptionText.OneLine(letter.ErrorMessage));
        return new HandleResult(HandleStatus.DeadLettered);
    }

    /// <summary>
    /// The span for this attempt. Activity.Current is cleared first: with no valid parent, StartActivity would
    /// otherwise adopt whatever is current, and a message without a traceparent must start its own trace.
    /// HandleAsync is async, so clearing it doesn't reach the consume loop.
    /// </summary>
    private Activity? StartProcessActivity(ConsumeResult<byte[], byte[]> message, ActivityContext parent)
    {
        Activity.Current = null;
        var activity = TxnWatchTracing.Source.StartActivity($"process {message.Topic}", ActivityKind.Consumer, parent);
        activity?.SetTag(MessagingTags.System, MessagingTags.SystemKafka);
        activity?.SetTag(MessagingTags.DestinationName, message.Topic);
        activity?.SetTag(MessagingTags.Partition, message.Partition.Value.ToString(CultureInfo.InvariantCulture));
        activity?.SetTag(MessagingTags.Offset, message.Offset.Value);
        activity?.SetTag(MessagingTags.ConsumerGroup, groupId);
        return activity;
    }

    private static string? KeyText(byte[]? key) => key is null ? null : Encoding.UTF8.GetString(key);
}

internal static class ExceptionText
{
    /// <summary>"Type: message", plus the innermost cause when it says something different. One line for logs.</summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var text = $"{exception.GetType().Name}: {OneLine(exception.Message)}";
        var root = exception.GetBaseException();
        return ReferenceEquals(root, exception) || root.Message == exception.Message
            ? text
            : $"{text} ({root.GetType().Name}: {OneLine(root.Message)})";
    }

    /// <summary>
    /// Line breaks and the whitespace around them become one space. Npgsql puts a blank line and "DETAIL: …" inside
    /// PostgresException.Message, which would split one log event over several console lines. The DLQ header keeps
    /// the message as it was.
    /// </summary>
    public static string OneLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return text.AsSpan().ContainsAny('\r', '\n')
            ? string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : text;
    }

    /// <summary>The PostgreSQL error if there is one (it names the SQLSTATE), else the innermost exception.</summary>
    public static Exception MostSpecific(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException)
            {
                return current;
            }
        }

        return exception.GetBaseException();
    }
}
