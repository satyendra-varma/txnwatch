namespace TxnWatch.Domain;

/// <summary>Where the customer initiated the transaction.</summary>
public enum Channel
{
    Branch,
    Atm,
    Online,
}
