using TxnWatch.Domain;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// PostgreSQL timestamps resolve microseconds; .NET ticks are 100 ns, and the generator writes all 7 digits.
/// The monitor cuts event time to microseconds once, before it stores or evaluates anything, so the time a rule
/// sees for the current transaction is exactly the time it will later read back as history, and a redelivered
/// message compares equal to the row it already wrote.
/// </summary>
internal static class PostgresPrecision
{
    private const long TicksPerMicrosecond = TimeSpan.TicksPerMicrosecond;

    public static DateTimeOffset ToMicroseconds(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TicksPerMicrosecond), value.Offset);

    public static Transaction Normalize(Transaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return transaction.OccurredAt.Ticks % TicksPerMicrosecond == 0
            ? transaction
            : new Transaction(transaction.TransactionId, transaction.AccountId, ToMicroseconds(transaction.OccurredAt),
                transaction.Amount, transaction.Currency, transaction.Type, transaction.Channel, transaction.CounterpartyCountry);
    }
}
