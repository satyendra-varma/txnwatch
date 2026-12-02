using System.Text;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.Kafka;
using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Kafka;
using TxnWatch.Kafka;
using Xunit;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// Produces through the real <see cref="TransactionProducer"/> (the generator's own code path) to a real
/// broker, reads everything back, and checks what M2 will depend on: per-account partition affinity
/// and order, the JSON contract, and the headers.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class KafkaRoundTripTests : IAsyncLifetime
{
    // Read from docker-compose.yml (copied next to this assembly), so the test always runs the broker
    // version local dev runs, and there is one Kafka image on disk, not two.
    private static readonly string KafkaImage = ReadKafkaImageFromCompose();
    private const string Topic = Topics.Transactions;
    private const int PartitionCount = 3;
    private const string TargetAccount = "DEMO-INTEGRATION";
    private const int TargetMessages = 20;
    private const int OtherAccounts = 30;

    private readonly KafkaContainer kafka = new KafkaBuilder(KafkaImage)
        .WithEnvironment("KAFKA_AUTO_CREATE_TOPICS_ENABLE", "false") // as in docker-compose: topics are provisioned
        .Build();

    public async ValueTask InitializeAsync()
    {
        await kafka.StartAsync(TestContext.Current.CancellationToken);

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = kafka.GetBootstrapAddress() }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = Topic, NumPartitions = PartitionCount, ReplicationFactor = 1 }]);
    }

    public async ValueTask DisposeAsync() => await kafka.DisposeAsync();

    [Fact]
    public async Task Produce_OneAccountAmongOthers_SamePartitionInOrderWithContractAndHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        var sent = BuildInterleavedTransactions();

        // --- Produce through the generator's producer, the way the worker does (enqueue + flush) ---
        var options = Options.Create(new GeneratorOptions { BootstrapServers = kafka.GetBootstrapAddress(), Topic = Topic });
        using (var producer = new TransactionProducer(options, NullLogger<TransactionProducer>.Instance, new StubLifetime()))
        {
            Assert.Equal(TopicStatus.Exists, producer.CheckTopic(TimeSpan.FromSeconds(10)).Status);

            foreach (var (transaction, scenario) in sent)
            {
                await producer.EnqueueAsync(transaction, scenario, ct);
            }

            Assert.Equal(0, producer.Flush(TimeSpan.FromSeconds(30)));
            Assert.Equal(new ProducerCounters(sent.Count, sent.Count, 0), producer.Counters);
        }

        // --- Consume everything back ---
        var received = ConsumeAll(sent.Count, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(sent.Count, received.Count);

        // 1. One account, one partition, in the order it was produced.
        var target = received.Where(r => r.Message.Key == TargetAccount).OrderBy(r => r.Offset.Value).ToList();
        Assert.Equal(TargetMessages, target.Count);
        Assert.Single(target.Select(r => r.Partition.Value).Distinct());
        Assert.Equal(
            sent.Where(s => s.Transaction.AccountId == TargetAccount).Select(s => s.Transaction.TransactionId),
            target.Select(r => TransactionEventJson.Deserialize(r.Message.Value).TransactionId));

        // 2. Every key lands where the Java client would put it (Murmur2Random), and keys spread out.
        Assert.All(received, r => Assert.Equal(JavaDefaultPartitioner.PartitionFor(r.Message.Key, PartitionCount), r.Partition.Value));
        Assert.Equal(PartitionCount, received.Select(r => r.Partition.Value).Distinct().Count());

        // 3. The JSON contract round-trips, with schemaVersion 1.
        var sentById = sent.ToDictionary(s => s.Transaction.TransactionId);
        Assert.All(received, r =>
        {
            Assert.Contains("\"schemaVersion\":1,", Encoding.UTF8.GetString(r.Message.Value), StringComparison.Ordinal);
            var evt = TransactionEventJson.Deserialize(r.Message.Value);
            Assert.Equal(TransactionEventMapper.ToEvent(sentById[evt.TransactionId].Transaction), evt);
            Assert.Equal(evt.AccountId, r.Message.Key);
        });

        // 4. Both headers on every message; traceparent is W3C-shaped and new per transaction.
        Assert.All(received, r =>
        {
            Assert.Matches(TraceParentPattern(), Header(r, MessageHeaders.TraceParent));
            var evt = TransactionEventJson.Deserialize(r.Message.Value);
            Assert.Equal(sentById[evt.TransactionId].Scenario, Header(r, MessageHeaders.DemoScenario));
        });
        Assert.Equal(received.Count, received.Select(r => Header(r, MessageHeaders.TraceParent)).Distinct().Count());
    }

    private static List<(Transaction Transaction, string Scenario)> BuildInterleavedTransactions()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var result = new List<(Transaction, string)>();
        var other = 0;

        // 60 messages: the target account every third message (20), 30 other accounts in between (40).
        // Order must survive the interleaving.
        for (var i = 0; i < TargetMessages * 3; i++)
        {
            var isTarget = i % 3 == 0;
            var accountId = isTarget ? TargetAccount : $"ACC-{(other++ % OtherAccounts) + 1:D6}";
            var tx = new Transaction(
                Guid.CreateVersion7(),
                accountId,
                start.AddSeconds(i),
                12.34m + i,
                "CAD",
                TransactionType.CardPayment,
                Channel.Online,
                "CA");
            result.Add((tx, isTarget ? ScenarioNames.VelocityNearMiss : ScenarioNames.None));
        }

        return result;
    }

    private List<ConsumeResult<string, byte[]>> ConsumeAll(int expected, TimeSpan timeout, CancellationToken ct)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = kafka.GetBootstrapAddress(),
            GroupId = $"integration-test-{Guid.NewGuid():N}",
            EnableAutoCommit = false,
        };

        using var consumer = new ConsumerBuilder<string, byte[]>(config).Build();
        consumer.Assign(Enumerable.Range(0, PartitionCount).Select(p => new TopicPartitionOffset(Topic, p, Offset.Beginning)));

        var results = new List<ConsumeResult<string, byte[]>>();
        var deadline = DateTime.UtcNow + timeout;
        while (results.Count < expected && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result is { IsPartitionEOF: false, Message: not null })
            {
                results.Add(result);
            }
        }

        consumer.Close();
        return results;
    }

    private static string Header(ConsumeResult<string, byte[]> result, string name) =>
        result.Message.Headers.TryGetLastBytes(name, out var bytes)
            ? Encoding.ASCII.GetString(bytes)
            : throw new Xunit.Sdk.XunitException($"Header '{name}' missing on offset {result.TopicPartitionOffset}.");

    private static string ReadKafkaImageFromCompose()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "docker-compose.yml");
        var match = KafkaImageAnchor().Match(File.ReadAllText(path));
        return match.Success
            ? match.Groups["image"].Value
            : throw new InvalidOperationException($"No 'x-kafka-image: &kafka-image <image>' line in {path}.");
    }

    [GeneratedRegex("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$")]
    private static partial Regex TraceParentPattern();

    [GeneratedRegex(@"^x-kafka-image:\s*&kafka-image\s+(?<image>\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex KafkaImageAnchor();
}
