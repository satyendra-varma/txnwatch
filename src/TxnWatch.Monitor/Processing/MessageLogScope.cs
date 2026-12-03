using System.Globalization;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// The per-message logging scope: Partition, Offset, AccountId, TransactionId and TraceId as structured fields for
/// any sink, plus MessageContext, the same facts as one short suffix for the console template
/// (<c>{Message:lj}{MessageContext:l}</c>). Lines outside a message have no MessageContext and render without it.
/// </summary>
internal static class MessageLogScope
{
    public static List<KeyValuePair<string, object?>> Create(int partition, long offset, string? accountId, Guid? transactionId, string? traceId)
    {
        var context = string.Create(CultureInfo.InvariantCulture, $" [p{partition}@{offset}");
        if (accountId is not null)
        {
            context += " " + accountId;
        }

        if (transactionId is { } id)
        {
            context += string.Create(CultureInfo.InvariantCulture, $" tx {id}");
        }

        if (traceId is not null)
        {
            context += " trace " + traceId;
        }

        return
        [
            new("Partition", partition),
            new("Offset", offset),
            new("AccountId", accountId),
            new("TransactionId", transactionId),
            new("TraceId", traceId),
            new("MessageContext", context + "]"),
        ];
    }
}
