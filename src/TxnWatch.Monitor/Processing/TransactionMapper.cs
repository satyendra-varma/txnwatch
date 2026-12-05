using TxnWatch.Contracts;
using TxnWatch.Domain;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// Wire to domain, the mirror of the generator's mapper. Explicit switches, never a cast or a name lookup: a new
/// wire member fails loudly here (and in the "every member maps" unit test) instead of mapping to the wrong thing.
/// The Domain constructor then enforces the invariants (positive amount, ISO codes, UTC).
/// </summary>
internal static class TransactionMapper
{
    /// <exception cref="ArgumentException">The event breaks a domain invariant.</exception>
    public static Transaction ToDomain(TransactionEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        return new Transaction(
            e.TransactionId, e.AccountId, e.OccurredAt, e.Amount, e.Currency, Map(e.Type), Map(e.Channel), e.CounterpartyCountry);
    }

    public static TransactionType Map(TransactionEventType type) => type switch
    {
        TransactionEventType.CashDeposit => TransactionType.CashDeposit,
        TransactionEventType.CashWithdrawal => TransactionType.CashWithdrawal,
        TransactionEventType.Wire => TransactionType.Wire,
        TransactionEventType.CardPayment => TransactionType.CardPayment,
        TransactionEventType.Transfer => TransactionType.Transfer,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "No domain value for this wire transaction type."),
    };

    public static Channel Map(TransactionEventChannel channel) => channel switch
    {
        TransactionEventChannel.Branch => Channel.Branch,
        TransactionEventChannel.Atm => Channel.Atm,
        TransactionEventChannel.Online => Channel.Online,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "No domain value for this wire channel."),
    };
}
