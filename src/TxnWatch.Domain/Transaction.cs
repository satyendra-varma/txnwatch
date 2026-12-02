namespace TxnWatch.Domain;

/// <summary>
/// One account transaction as the AML rules see it. The constructor enforces the invariants,
/// so an invalid transaction can't exist in memory.
/// </summary>
public sealed record Transaction
{
    public Transaction(
        Guid transactionId,
        string accountId,
        DateTimeOffset occurredAt,
        decimal amount,
        string currency,
        TransactionType type,
        Channel channel,
        string counterpartyCountry)
    {
        if (transactionId == Guid.Empty)
        {
            throw new ArgumentException("TransactionId must not be empty.", nameof(transactionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        if (occurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("OccurredAt must be UTC (offset zero).", nameof(occurredAt));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        if (!IsUpperAsciiCode(currency, 3))
        {
            throw new ArgumentException("Currency must be an ISO 4217 code such as CAD.", nameof(currency));
        }

        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown transaction type.");
        }

        if (!Enum.IsDefined(channel))
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unknown channel.");
        }

        if (!IsUpperAsciiCode(counterpartyCountry, 2))
        {
            throw new ArgumentException("CounterpartyCountry must be an ISO 3166-1 alpha-2 code such as CA.", nameof(counterpartyCountry));
        }

        TransactionId = transactionId;
        AccountId = accountId;
        OccurredAt = occurredAt;
        Amount = amount;
        Currency = currency;
        Type = type;
        Channel = channel;
        CounterpartyCountry = counterpartyCountry;
    }

    public Guid TransactionId { get; }

    public string AccountId { get; }

    /// <summary>Event time: when the transaction happened, not when anyone processed it.</summary>
    public DateTimeOffset OccurredAt { get; }

    /// <summary>Money is always <see cref="decimal"/>: binary floating point can't represent 0.10 exactly.</summary>
    public decimal Amount { get; }

    public string Currency { get; }

    public TransactionType Type { get; }

    public Channel Channel { get; }

    public string CounterpartyCountry { get; }

    public bool IsCash => Type is TransactionType.CashDeposit or TransactionType.CashWithdrawal;

    private static bool IsUpperAsciiCode(string? value, int length) =>
        value is not null && value.Length == length && value.All(char.IsAsciiLetterUpper);
}
