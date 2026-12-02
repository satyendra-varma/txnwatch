using TxnWatch.Domain;

namespace TxnWatch.Generator.Traffic;

/// <summary>
/// Transactions that belong together, all on one account, in the order they must be produced
/// (ascending occurredAt). Normal traffic is a batch of one with scenario "none".
/// </summary>
internal sealed record ScenarioBatch(string Scenario, string AccountId, IReadOnlyList<Transaction> Transactions);
