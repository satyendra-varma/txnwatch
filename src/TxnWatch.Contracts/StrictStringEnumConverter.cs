using System.Text.Json;
using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>
/// Enums travel as their names, and integers are rejected on read: "type": 3 means nothing to a
/// Java consumer and silently changes meaning if someone reorders the enum.
/// </summary>
internal sealed class StrictStringEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public StrictStringEnumConverter()
        : base(namingPolicy: null, allowIntegerValues: false)
    {
    }
}
