using System.Globalization;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// The per-message logging scope: Partition, Offset, AccountId and TransactionId as structured fields for any sink,
/// plus MessageContext, the same facts and the TraceId as one short suffix for the console template
/// (<c>{Message:lj}{MessageContext:l}</c>). Lines outside a message have no MessageContext and render without it.
/// No TraceId property: Serilog takes TraceId and SpanId from Activity.Current, the one source. The caller passes
/// that activity's TraceId for the suffix.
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
            new("MessageContext", context + "]"),
        ];
    }
}
