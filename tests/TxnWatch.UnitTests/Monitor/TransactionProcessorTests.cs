using TxnWatch.Domain;
using TxnWatch.Monitor.Processing;
using TxnWatch.Persistence;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>The pure parts of processing: storage precision and the redelivery comparison.</summary>
public class TransactionProcessorTests
{
    private static readonly DateTimeOffset At = new DateTimeOffset(2026, 3, 15, 14, 30, 5, TimeSpan.Zero).AddTicks(1_234_567);

    private static Transaction Tx(DateTimeOffset? at = null, decimal amount = 100m, string account = "ACC-000001",
        TransactionType type = TransactionType.CashDeposit, Channel channel = Channel.Branch, string country = "CA", string currency = "CAD") =>
        new(Guid.Parse("0193a5b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b"), account, at ?? At, amount, currency, type, channel, country);

    [Fact]
    public void ToMicroseconds_DropsTheLastTickDigit()
    {
        var result = PostgresPrecision.ToMicroseconds(At);

        Assert.Equal(At.Ticks - 7, result.Ticks);
        Assert.Equal(TimeSpan.Zero, result.Offset);
    }

    [Fact]
    public void Normalize_SubMicrosecondTime_TruncatesOnlyTheTime()
    {
        var tx = Tx();

        var normalized = PostgresPrecision.Normalize(tx);

        Assert.Equal(At.Ticks - 7, normalized.OccurredAt.Ticks);
        Assert.Equal(tx.TransactionId, normalized.TransactionId);
        Assert.Equal(tx.Amount, normalized.Amount);
        Assert.Equal(tx.AccountId, normalized.AccountId);
    }

    [Fact]
    public void Normalize_AlreadyMicroseconds_ReturnsTheSameInstance()
    {
        var tx = Tx(at: PostgresPrecision.ToMicroseconds(At));

        Assert.Same(tx, PostgresPrecision.Normalize(tx));
    }

    [Fact]
    public void Differences_StoredRowVsSameMessageAtFullPrecision_None()
    {
        // The row came back from PostgreSQL in microseconds; the redelivered message still has 100 ns ticks.
        var stored = Tx(at: PostgresPrecision.ToMicroseconds(At));

        Assert.Empty(TransactionProcessor.Differences(stored, Tx()));
    }

    public static TheoryData<string> Fields() =>
    [
        nameof(Transaction.AccountId),
        nameof(Transaction.OccurredAt),
        nameof(Transaction.Amount),
        nameof(Transaction.Currency),
        nameof(Transaction.Type),
        nameof(Transaction.Channel),
        nameof(Transaction.CounterpartyCountry),
    ];

    [Theory]
    [MemberData(nameof(Fields))]
    public void Differences_OneFieldChanged_NamesIt(string field)
    {
        var stored = Tx(at: PostgresPrecision.ToMicroseconds(At));
        var incoming = field switch
        {
            nameof(Transaction.AccountId) => Tx(account: "ACC-000002"),
            nameof(Transaction.OccurredAt) => Tx(at: At.AddSeconds(1)),
            nameof(Transaction.Amount) => Tx(amount: 100.01m),
            nameof(Transaction.Currency) => Tx(currency: "USD"),
            nameof(Transaction.Type) => Tx(type: TransactionType.Wire),
            nameof(Transaction.Channel) => Tx(channel: Channel.Atm),
            _ => Tx(country: "IR"),
        };

        Assert.Equal([field], TransactionProcessor.Differences(stored, incoming));
    }

    [Fact]
    public void Differences_AmountScaleOnly_IsNotADifference()
    {
        // numeric(18,2) reads back 100.00 for a message that said 100: same money.
        Assert.Empty(TransactionProcessor.Differences(Tx(at: PostgresPrecision.ToMicroseconds(At), amount: 100.00m), Tx(amount: 100m)));
    }
}
