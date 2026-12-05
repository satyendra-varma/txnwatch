using TxnWatch.Domain;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// What the database keeps is what the rules evaluate, so a redelivered message compares equal to the row it already
/// wrote:
/// <list type="bullet">
/// <item>Timestamps: PostgreSQL resolves microseconds; .NET ticks are 100 ns, and the generator writes all 7 digits.
/// The monitor cuts event time to microseconds once, before it stores or evaluates anything.</item>
/// <item>Amounts: <c>numeric(18,2)</c> silently rounds a third decimal on INSERT. Nothing can be cut there without
/// changing the money, so <see cref="MessageParser"/> rejects such an amount instead (<see cref="HasAmountScale"/>).</item>
/// </list>
/// </summary>
internal static class PostgresPrecision
{
    /// <summary>Total digits of the <c>amount</c> column.</summary>
    public const int AmountPrecision = 18;

    /// <summary>Decimal places of the <c>amount</c> column: cents.</summary>
    public const int AmountScale = 2;

    private const long TicksPerMicrosecond = TimeSpan.TicksPerMicrosecond;

    /// <summary>
    /// True when the amount has no more than <see cref="AmountScale"/> decimal places by value: 50.000 is fine (it is
    /// 50.00), 9999.995 is not (PostgreSQL would store 10000.00).
    /// </summary>
    public static bool HasAmountScale(decimal amount) => amount == decimal.Round(amount, AmountScale);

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
