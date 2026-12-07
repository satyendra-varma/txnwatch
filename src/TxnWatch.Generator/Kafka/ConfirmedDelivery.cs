using Confluent.Kafka;

namespace TxnWatch.Generator.Kafka;

/// <summary>A message the broker acknowledged, and the TraceId it carries in its traceparent header.</summary>
internal sealed record ConfirmedDelivery<TValue>(DeliveryResult<string, TValue> Result, string? TraceId);
