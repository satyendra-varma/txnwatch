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
/// stream, waits for the broker's acknowledgement, and prints where each message landed and its TraceId.
/// The broken-message demos (broken-*, or "broken" for all four) send bytes the monitor must dead-letter.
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

        IReadOnlyList<ScenarioDefinition> selected = [];
        IReadOnlyList<BrokenMessageDefinition> broken = [];
        if (args[0] == "all")
        {
            selected = ScenarioCatalog.All; // the 8 AML scenarios; broken messages only on request
        }
        else if (args[0] == "broken")
        {
            broken = BrokenMessageCatalog.All;
        }
        else if (ScenarioCatalog.TryGet(args[0], out var scenario))
        {
            selected = [scenario];
        }
        else if (BrokenMessageCatalog.TryGet(args[0], out var brokenMessage))
        {
            broken = [brokenMessage];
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

            foreach (var definition in broken)
            {
                var message = definition.Build(ScenarioAccountIds.NewDemo(), time.GetUtcNow(), o.Currency);
                var result = await producer.ProduceRawAndConfirmAsync(message.AccountId, message.TransactionId, message.Body, message.Name);

                Print(definition, message, result);
            }
        }
        catch (ProduceException<string, TransactionEvent> ex)
        {
            output.WriteLine($"Delivery failed: {ex.Error.Code} {ex.Error.Reason}");
            return 3;
        }
        catch (ProduceException<string, byte[]> ex)
        {
            output.WriteLine($"Delivery failed: {ex.Error.Code} {ex.Error.Reason}");
            return 3;
        }
        finally
        {
            producer.Flush(o.FlushTimeout);
        }

        output.WriteLine();
        if (selected.Count > 0)
        {
            output.WriteLine($"Find them in Kafka UI: http://localhost:8080 (or the KAFKA_UI_PORT in your .env) > Topics > {o.Topic} > Messages, search for the AccountId above.");
        }

        if (broken.Count > 0)
        {
            output.WriteLine($"With the monitor running, they land in Kafka UI > Topics > {Topics.TransactionsDeadLetter} > Messages: the x-dlq-* headers say why, the value is the original bytes.");
        }

        output.WriteLine("Follow one in Splunk (profile splunk): http://127.0.0.1:8000 > TxnWatch > Overview, paste a TraceId (the <- alert row ends in an alert).");
        output.WriteLine("Or search: | savedsearch \"TxnWatch - follow a trace\" trace_id=<TraceId>");

        return 0;
    }

    private void Print(BrokenMessageDefinition definition, BrokenMessage message, ConfirmedDelivery<byte[]> delivery)
    {
        var result = delivery.Result;
        var sb = new StringBuilder()
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"{definition.Name}: {definition.Shape}")
            .AppendLine(CultureInfo.InvariantCulture, $"  Expected : {definition.Expectation}")
            .AppendLine(CultureInfo.InvariantCulture, $"  AccountId: {message.AccountId}   (Kafka key; partition {result.Partition.Value}, offset {result.Offset.Value})")
            .AppendLine(CultureInfo.InvariantCulture, $"  TransactionId {message.TransactionId}, {message.Body.Length} bytes")
            .AppendLine(CultureInfo.InvariantCulture, $"  TraceId  : {delivery.TraceId ?? "-"}");

        output.Write(sb.ToString());
    }

    private void Print(ScenarioDefinition definition, ScenarioBatch batch, ConfirmedDelivery<TransactionEvent>[] deliveries)
    {
        var partitions = string.Join(", ", deliveries.Select(d => d.Result.Partition.Value).Distinct());
        var sb = new StringBuilder()
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"{definition.Name}: {definition.Shape}")
            .AppendLine(CultureInfo.InvariantCulture, $"  Expected : {definition.Expectation}")
            .AppendLine(CultureInfo.InvariantCulture, $"  AccountId: {batch.AccountId}   (Kafka key; partition {partitions})")
            .AppendLine("   #  TransactionId                         Type            Amount  Cntry  OccurredAt (UTC)          Part  Offset  TraceId");

        for (var i = 0; i < deliveries.Length; i++)
        {
            var result = deliveries[i].Result;
            var e = result.Message.Value;

            // The rules raise the alert on the transaction that completes the pattern: the scenario's last one.
            var marker = definition.FiresAlert && i == deliveries.Length - 1 ? "  <- alert" : string.Empty;
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"  {i + 1,2}  {e.TransactionId}  {e.Type,-12}  {e.Amount,10:0.00} {e.Currency}  {e.CounterpartyCountry,-5}  {e.OccurredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z      {result.Partition.Value,4}  {result.Offset.Value,6}  {deliveries[i].TraceId ?? "-"}{marker}");
        }

        output.Write(sb.ToString());
    }

    private void PrintUsage()
    {
        output.WriteLine("Usage: dotnet run --project src/TxnWatch.Generator -- demo <scenario|all|broken|list>");
        output.WriteLine();
        output.WriteLine("AML scenarios (\"all\" sends these 8):");
        foreach (var s in ScenarioCatalog.All)
        {
            output.WriteLine($"  {s.Name,-28} {s.Shape}");
            output.WriteLine($"  {string.Empty,-28} -> {s.Expectation}");
        }

        output.WriteLine();
        output.WriteLine("Broken messages for the dead-letter queue (\"broken\" sends these 4):");
        foreach (var b in BrokenMessageCatalog.All)
        {
            output.WriteLine($"  {b.Name,-28} {b.Shape}");
            output.WriteLine($"  {string.Empty,-28} -> {b.Expectation}");
        }
    }
}
