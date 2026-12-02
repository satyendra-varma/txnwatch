using TxnWatch.Contracts;
using TxnWatch.Domain;

namespace TxnWatch.Generator.Kafka;

/// <summary>
/// Domain to wire. Explicit switches, never a cast or a name lookup: renaming or reordering a domain
/// enum member can't silently change what goes on the wire, and a new member fails loudly here
/// (and in the "every member maps" unit test).
/// </summary>
internal static class TransactionEventMapper
{
    public static TransactionEvent ToEvent(Transaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return new TransactionEvent
        {
            SchemaVersion = TransactionEvent.CurrentSchemaVersion,
            TransactionId = transaction.TransactionId,
            AccountId = transaction.AccountId,
            OccurredAt = transaction.OccurredAt,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            Type = Map(transaction.Type),
            Channel = Map(transaction.Channel),
            CounterpartyCountry = transaction.CounterpartyCountry,
        };
    }

    public static TransactionEventType Map(TransactionType type) => type switch
    {
        TransactionType.CashDeposit => TransactionEventType.CashDeposit,
        TransactionType.CashWithdrawal => TransactionEventType.CashWithdrawal,
        TransactionType.Wire => TransactionEventType.Wire,
        TransactionType.CardPayment => TransactionEventType.CardPayment,
        TransactionType.Transfer => TransactionEventType.Transfer,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "No wire value for this transaction type."),
    };

    public static TransactionEventChannel Map(Channel channel) => channel switch
    {
        Channel.Branch => TransactionEventChannel.Branch,
        Channel.Atm => TransactionEventChannel.Atm,
        Channel.Online => TransactionEventChannel.Online,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "No wire value for this channel."),
    };
}
