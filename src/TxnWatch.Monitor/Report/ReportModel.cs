namespace TxnWatch.Monitor.Report;

// ---- Inputs: what the report reads. Kafka is the record of what was sent; PostgreSQL of what was detected. ----

/// <summary>One record on the transactions topic.</summary>
/// <param name="Scenario">The x-demo-scenario header, or null when absent.</param>
/// <param name="TransactionId">Null when the body can't be parsed (a broken message).</param>
internal sealed record SourceMessage(int Partition, long Offset, string? AccountId, string? Scenario, Guid? TransactionId);

/// <summary>One record on the DLQ topic, described by its x-dlq-* headers.</summary>
internal sealed record DeadLetterRecord(string? ErrorType, string? OriginalTopic, int? OriginalPartition, long? OriginalOffset, string? Scenario);

internal sealed record StoredTransaction(Guid TransactionId, string AccountId, string? Scenario, int SourcePartition, long SourceOffset);

/// <summary>An alert with the scenario of the transaction that raised it.</summary>
internal sealed record StoredAlert(Guid TransactionId, string AccountId, string RuleId, string? Scenario);

/// <summary>A partition of the transactions topic and the monitor group's committed offset on it (null: never committed).</summary>
internal sealed record PartitionPosition(int Partition, long LowWatermark, long HighWatermark, long? Committed)
{
    /// <summary>Messages the group has not committed yet. With no commit, everything still on the topic.</summary>
    public long Lag => HighWatermark - (Committed ?? LowWatermark);
}

internal sealed record ReportInputs(
    string Topic,
    string DeadLetterTopic,
    string GroupId,
    IReadOnlyList<SourceMessage> Messages,
    IReadOnlyList<DeadLetterRecord> DeadLetters,
    IReadOnlyList<StoredTransaction> Transactions,
    IReadOnlyList<StoredAlert> Alerts,
    int DuplicateAlertPairs,
    IReadOnlyList<PartitionPosition> Partitions);

// ---- Output: rows to print and checks that decide the exit code. ----

internal sealed record RuleRow(string RuleId, int Alerts);

/// <param name="ExpectedRule">The rule a batch of this scenario must fire once; null for near-misses and normal traffic.</param>
/// <param name="BatchesDetected">Trigger scenarios only: batches with exactly one alert, of the expected rule.</param>
internal sealed record ScenarioRow(
    string Scenario,
    string? ExpectedRule,
    int MessagesSent,
    int MessagesStored,
    int BatchesSent,
    int BatchesDetected,
    int Alerts,
    int UnexpectedAlerts);

/// <param name="Sent">Messages of this broken demo on the transactions topic.</param>
/// <param name="DeadLettered">Distinct original messages of this demo in the DLQ.</param>
internal sealed record BrokenRow(string Name, string ExpectedReason, int Sent, int DeadLettered, int WithExpectedReason);

internal sealed record DeadLetterSummary(int Records, int DistinctMessages, IReadOnlyList<(string ErrorType, int Count)> ByErrorType, IReadOnlyList<BrokenRow> Broken);

internal sealed record ReportCheck(string Name, bool Passed, string Detail);

internal sealed record MonitorReport(
    ReportInputs Inputs,
    IReadOnlyList<RuleRow> Rules,
    IReadOnlyList<ScenarioRow> Scenarios,
    DeadLetterSummary DeadLetters,
    IReadOnlyList<PartitionPosition> Lag,
    IReadOnlyList<ReportCheck> Checks)
{
    public bool AllPassed => Checks.All(c => c.Passed);

    public long TotalLag => Lag.Sum(p => p.Lag);
}
