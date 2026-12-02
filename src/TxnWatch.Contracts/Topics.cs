namespace TxnWatch.Contracts;

/// <summary>Topic names. Topics are provisioned outside the apps (docker compose's kafka-init here).</summary>
public static class Topics
{
    public const string Transactions = "transactions";

    public const string TransactionsDeadLetter = "transactions.dlq";
}
