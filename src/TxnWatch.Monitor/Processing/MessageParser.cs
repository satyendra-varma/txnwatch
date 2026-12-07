using System.Globalization;
using System.Text;
using System.Text.Json;
using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Persistence;

namespace TxnWatch.Monitor.Processing;

/// <summary>The outcome of reading one raw Kafka record.</summary>
internal abstract record ParseResult;

internal sealed record ParsedMessage(Transaction Transaction) : ParseResult;

/// <summary>A message that can never be processed, whatever the retries: it goes straight to the DLQ.</summary>
/// <param name="Reason">One of <see cref="DeadLetterReasons"/>.</param>
internal sealed record RejectedMessage(string Reason, string Message, string? ExceptionType = null) : ParseResult;

/// <summary>
/// Raw bytes to a domain transaction, or a classified rejection. The monitor consumes byte[] and parses here, so a
/// poison message is data to route rather than an exception thrown out of Consume().
/// Order matters: empty body, then the schemaVersion peek, then full deserialization, then domain validation, the
/// amount's scale and the key check. The x-demo-scenario header is never read here: detection must not see the answer key.
/// </summary>
internal static class MessageParser
{
    public static ParseResult Parse(byte[]? key, byte[]? value)
    {
        if (value is null || value.Length == 0)
        {
            return new RejectedMessage(DeadLetterReasons.DeserializationFailed, "The message has no body.");
        }

        if (TransactionEventJson.TryReadSchemaVersion(value, out var version) && version != TransactionEvent.CurrentSchemaVersion)
        {
            return new RejectedMessage(DeadLetterReasons.UnsupportedSchemaVersion,
                $"schemaVersion {version} is not supported; this monitor reads version {TransactionEvent.CurrentSchemaVersion}.");
        }

        TransactionEvent wire;
        try
        {
            wire = TransactionEventJson.Deserialize(value);
        }
        catch (JsonException ex)
        {
            return new RejectedMessage(DeadLetterReasons.DeserializationFailed, ex.Message, ex.GetType().FullName);
        }

        Transaction transaction;
        try
        {
            transaction = TransactionMapper.ToDomain(wire);
        }
        catch (ArgumentException ex)
        {
            return new RejectedMessage(DeadLetterReasons.ValidationFailed, ex.Message, ex.GetType().FullName);
        }

        if (!PostgresPrecision.HasAmountScale(transaction.Amount))
        {
            return new RejectedMessage(DeadLetterReasons.ValidationFailed,
                $"Amount {transaction.Amount.ToString(CultureInfo.InvariantCulture)} has more than {PostgresPrecision.AmountScale} decimal places. " +
                $"Amounts are stored as numeric({PostgresPrecision.AmountPrecision},{PostgresPrecision.AmountScale}); rounding would store a different amount from the one the rules evaluated.");
        }

        var keyText = key is null ? null : Encoding.UTF8.GetString(key);
        if (!string.Equals(keyText, transaction.AccountId, StringComparison.Ordinal))
        {
            return new RejectedMessage(DeadLetterReasons.ValidationFailed, keyText is null
                ? $"The message has no key. The key must be the accountId ({transaction.AccountId}) so an account's transactions share one partition."
                : $"Key '{keyText}' differs from accountId '{transaction.AccountId}': the message may be on the wrong partition for its account.");
        }

        return new ParsedMessage(transaction);
    }
}
