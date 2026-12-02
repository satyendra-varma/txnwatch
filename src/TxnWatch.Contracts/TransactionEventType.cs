using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>
/// Wire values for <see cref="TransactionEvent.Type"/>. Deliberately separate from the Domain enum:
/// the domain can rename freely, the wire can't.
/// </summary>
[JsonConverter(typeof(StrictStringEnumConverter<TransactionEventType>))]
public enum TransactionEventType
{
    CashDeposit,
    CashWithdrawal,
    Wire,
    CardPayment,
    Transfer,
}
