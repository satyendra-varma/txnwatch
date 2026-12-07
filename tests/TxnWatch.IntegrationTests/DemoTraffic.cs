using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Domain.Rules;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Kafka;
using TxnWatch.Generator.Traffic;

namespace TxnWatch.IntegrationTests;

/// <summary>An AML scenario batch as it was produced, with where each message landed and its TraceId.</summary>
internal sealed record SentBatch(string Scenario, ScenarioBatch Batch, IReadOnlyList<ConfirmedDelivery<TransactionEvent>> Deliveries)
{
    /// <summary>The rule that must fire on the batch's last transaction, or null for a near-miss.</summary>
    public string? ExpectedRule => DemoTraffic.ExpectedRuleOf(Scenario);

    public Guid LastTransactionId => Batch.Transactions[^1].TransactionId;

    /// <summary>The TraceId of the last transaction: the one an alert is raised on.</summary>
    public string? LastTraceId => Deliveries[^1].TraceId;
}

/// <summary>A broken message as it was produced.</summary>
internal sealed record SentBroken(string Name, BrokenMessage Message, ConfirmedDelivery<byte[]> Delivery)
{
    public DeliveryResult<string, byte[]> Result => Delivery.Result;
}

/// <summary>
/// Produces what <c>demo all</c> and <c>demo broken</c> produce, by the same code: the ScenarioCatalog, the
/// BrokenMessageCatalog and the generator's TransactionProducer (acknowledged one batch at a time, as DemoCommand does).
/// </summary>
internal sealed class DemoTraffic : IDisposable
{
    private readonly TransactionProducer producer;
    private readonly AmlScenarioBuilder builder;
    private readonly string currency = "CAD";

    public DemoTraffic(string bootstrapServers, string topic, IEnumerable<string> highRiskCountries)
    {
        producer = new TransactionProducer(
            Options.Create(new GeneratorOptions { BootstrapServers = bootstrapServers, Topic = topic, Currency = currency }),
            NullLogger<TransactionProducer>.Instance,
            new StubLifetime());
        builder = new AmlScenarioBuilder(new Random(20261202), TimeProvider.System, highRiskCountries, currency);
    }

    /// <summary>The rule a scenario must trigger on its last transaction (null: none).</summary>
    public static string? ExpectedRuleOf(string scenario) => scenario switch
    {
        ScenarioNames.LargeCash => RuleIds.LargeCash,
        ScenarioNames.Structuring => RuleIds.Structuring,
        ScenarioNames.Velocity => RuleIds.Velocity,
        ScenarioNames.HighRiskCountry => RuleIds.HighRiskCountry,
        _ => null,
    };

    /// <summary>The 8 AML scenarios, each on a brand-new DEMO- account.</summary>
    public async Task<List<SentBatch>> SendAllScenariosAsync()
    {
        var sent = new List<SentBatch>();
        foreach (var definition in ScenarioCatalog.All)
        {
            var batch = definition.Build(builder, ScenarioAccountIds.NewDemo());
            var results = await Task.WhenAll(batch.Transactions.Select(tx => producer.ProduceAndConfirmAsync(tx, batch.Scenario)));
            sent.Add(new SentBatch(definition.Name, batch, results));
        }

        producer.Flush(TimeSpan.FromSeconds(10));
        return sent;
    }

    /// <summary>The 4 broken messages, each with a fresh DEMO- account.</summary>
    public async Task<List<SentBroken>> SendBrokenMessagesAsync()
    {
        var sent = new List<SentBroken>();
        foreach (var definition in BrokenMessageCatalog.All)
        {
            var message = definition.Build(ScenarioAccountIds.NewDemo(), TimeProvider.System.GetUtcNow(), currency);
            var result = await producer.ProduceRawAndConfirmAsync(message.AccountId, message.TransactionId, message.Body, message.Name);
            sent.Add(new SentBroken(definition.Name, message, result));
        }

        producer.Flush(TimeSpan.FromSeconds(10));
        return sent;
    }

    public void Dispose() => producer.Dispose();
}
