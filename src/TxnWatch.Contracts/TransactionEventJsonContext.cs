using System.Text.Json.Serialization;

namespace TxnWatch.Contracts;

/// <summary>
/// Compile-time (source-generated) serializer: no reflection at runtime, and the JSON shape is fixed
/// at build time.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(TransactionEvent))]
internal sealed partial class TransactionEventJsonContext : JsonSerializerContext;
