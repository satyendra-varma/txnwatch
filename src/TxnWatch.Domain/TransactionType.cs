namespace TxnWatch.Domain;

/// <summary>What kind of money movement a transaction is.</summary>
public enum TransactionType
{
    CashDeposit,
    CashWithdrawal,
    Wire,
    CardPayment,
    Transfer,
}
