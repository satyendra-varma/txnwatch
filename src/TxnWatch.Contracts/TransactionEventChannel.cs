using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>Wire values for <see cref="TransactionEvent.Channel"/>.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<TransactionEventChannel>))]
public enum TransactionEventChannel
{
    Branch,

    [JsonStringEnumMemberName("ATM")]
    Atm,

    Online,
}
