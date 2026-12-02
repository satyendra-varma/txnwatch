using TxnWatch.Domain;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Domain;

public class TransactionTests
{
    private static readonly DateTimeOffset At = TestClock.Fixed.GetUtcNow();

    private static Transaction Make(
        Guid? id = null,
        string account = "ACC-000001",
        DateTimeOffset? at = null,
        decimal amount = 10.00m,
        string currency = "CAD",
        TransactionType type = TransactionType.CardPayment,
        Channel channel = Channel.Online,
        string country = "CA") =>
        new(id ?? Guid.CreateVersion7(), account, at ?? At, amount, currency, type, channel, country);

    [Fact]
    public void Ctor_ValidArguments_Succeeds() =>
        Assert.Equal("ACC-000001", Make().AccountId);

    [Fact]
    public void Ctor_NonZeroOffset_Throws() =>
        Assert.Throws<ArgumentException>(() => Make(at: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(-5))));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Ctor_NonPositiveAmount_Throws(int amount) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(amount: amount));

    [Theory]
    [InlineData("cad")]
    [InlineData("CA")]
    [InlineData("CADX")]
    [InlineData("")]
    public void Ctor_BadCurrency_Throws(string currency) =>
        Assert.Throws<ArgumentException>(() => Make(currency: currency));

    [Theory]
    [InlineData("CAN")]
    [InlineData("ca")]
    [InlineData("C")]
    [InlineData("")]
    public void Ctor_BadCountry_Throws(string country) =>
        Assert.Throws<ArgumentException>(() => Make(country: country));

    [Fact]
    public void Ctor_EmptyGuid_Throws() =>
        Assert.Throws<ArgumentException>(() => Make(id: Guid.Empty));

    [Fact]
    public void Ctor_BlankAccount_Throws() =>
        Assert.Throws<ArgumentException>(() => Make(account: " "));

    [Fact]
    public void Ctor_UndefinedEnums_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(type: (TransactionType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => Make(channel: (Channel)99));
    }

    [Theory]
    [InlineData(TransactionType.CashDeposit, true)]
    [InlineData(TransactionType.CashWithdrawal, true)]
    [InlineData(TransactionType.Wire, false)]
    [InlineData(TransactionType.CardPayment, false)]
    [InlineData(TransactionType.Transfer, false)]
    public void IsCash_ByType_IsTrueOnlyForCashTypes(TransactionType type, bool expected) =>
        Assert.Equal(expected, Make(type: type).IsCash);

    [Fact]
    public void IsCash_CoversEveryTransactionType()
    {
        var cash = Enum.GetValues<TransactionType>().Where(t => Make(type: t).IsCash);

        Assert.Equal([TransactionType.CashDeposit, TransactionType.CashWithdrawal], cash);
    }
}
