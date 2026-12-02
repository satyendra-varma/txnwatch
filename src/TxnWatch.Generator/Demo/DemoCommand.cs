using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Kafka;
using TxnWatch.Generator.Traffic;
using TxnWatch.Kafka;

namespace TxnWatch.Generator.Demo;

/// <summary>
/// Fires one scenario (or all of them) on demand, through the same producer and settings as the
/// stream, waits for the broker's acknowledgement, and prints where each message landed.
/// </summary>
internal sealed class DemoCommand(TransactionProducer producer, IOptions<GeneratorOptions> options, TimeProvider time, TextWriter output)
{
    public async Task<int> RunAsync(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Count == 0 || args[0] is "list" or "help" or "-h" or "--help")
        {
            PrintUsage();
            return args.Count == 0 ? 1 : 0;
        }

        IReadOnlyList<ScenarioDefinition> selected;
        if (args[0] == "all")
        {
            selected = ScenarioCatalog.All;
        }
        else if (ScenarioCatalog.TryGet(args[0], out var scenario))
        {
            selected = [scenario];
        }
        else
        {
            output.WriteLine($"Unknown scenario '{args[0]}'.");
            PrintUsage();
            return 1;
        }

        var check = producer.CheckTopic(TimeSpan.FromSeconds(5));
        if (check.Status != TopicStatus.Exists)
        {
            output.WriteLine(check.Status == TopicStatus.Missing
                ? $"Topic '{producer.Topic}' does not exist. Run 'docker compose up -d' first."
                : $"Kafka is not reachable at {options.Value.BootstrapServers} ({check.Reason}). Run 'docker compose up -d' first.");
            return 2;
        }

        var o = options.Value;
        var random = o.RandomSeed is { } seed ? new Random(seed) : new Random();
        var builder = new AmlScenarioBuilder(random, time, o.HighRiskCountries, o.Currency);

        try
        {
            foreach (var definition in selected)
            {
                var batch = definition.Build(builder, ScenarioAccountIds.NewDemo());

                // Enqueue all first (in order), then await: same per-partition order, one round trip.
                var pending = batch.Transactions.Select(tx => producer.ProduceAndConfirmAsync(tx, batch.Scenario)).ToList();
                var results = await Task.WhenAll(pending);

                Print(definition, batch, results);
            }
        }
        catch (ProduceException<string, TransactionEvent> ex)
        {
            output.WriteLine($"Delivery failed: {ex.Error.Code} {ex.Error.Reason}");
            return 3;
        }
        finally
        {
            producer.Flush(o.FlushTimeout);
        }

        output.WriteLine($"Find them in Kafka UI: http://localhost:8080 (or the KAFKA_UI_PORT in your .env) > Topics > {o.Topic} > Messages, search for the AccountId above.");
        return 0;
    }

    private void Print(ScenarioDefinition definition, ScenarioBatch batch, DeliveryResult<string, TransactionEvent>[] results)
    {
        var partitions = string.Join(", ", results.Select(r => r.Partition.Value).Distinct());
        var sb = new StringBuilder()
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"{definition.Name}: {definition.Shape}")
            .AppendLine(CultureInfo.InvariantCulture, $"  Expected : {definition.Expectation}")
            .AppendLine(CultureInfo.InvariantCulture, $"  AccountId: {batch.AccountId}   (Kafka key; partition {partitions})")
            .AppendLine("   #  TransactionId                         Type            Amount  Cntry  OccurredAt (UTC)          Part  Offset");

        for (var i = 0; i < results.Length; i++)
        {
            var e = results[i].Message.Value;
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"  {i + 1,2}  {e.TransactionId}  {e.Type,-12}  {e.Amount,10:0.00} {e.Currency}  {e.CounterpartyCountry,-5}  {e.OccurredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z      {results[i].Partition.Value,4}  {results[i].Offset.Value}");
        }

        output.Write(sb.ToString());
    }

    private void PrintUsage()
    {
        output.WriteLine("Usage: dotnet run --project src/TxnWatch.Generator -- demo <scenario|all|list>");
        output.WriteLine();
        foreach (var s in ScenarioCatalog.All)
        {
            output.WriteLine($"  {s.Name,-28} {s.Shape}");
            output.WriteLine($"  {string.Empty,-28} -> {s.Expectation}");
        }
    }
}
