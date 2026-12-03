using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Npgsql;
using Testcontainers.PostgreSql;
using TxnWatch.Contracts;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// Everything one test owns: its two topics (3 partitions for the source, 1 for the DLQ), its consumer group and its
/// database. Names are unique per test, so tests share containers without seeing each other's data.
/// </summary>
internal sealed class TestRun
{
    public const int SourcePartitions = 3;

    private TestRun(string bootstrapServers, string topic, string deadLetterTopic, string groupId, string connectionString)
    {
        BootstrapServers = bootstrapServers;
        Topic = topic;
        DeadLetterTopic = deadLetterTopic;
        GroupId = groupId;
        ConnectionString = connectionString;
    }

    public string BootstrapServers { get; }

    public string Topic { get; }

    public string DeadLetterTopic { get; }

    public string GroupId { get; }

    public string ConnectionString { get; }

    /// <param name="queryTimeoutSeconds">Npgsql Timeout and Command Timeout: small for the outage test, so a frozen database fails fast.</param>
    public static async Task<TestRun> CreateAsync(
        string bootstrapServers, PostgreSqlContainer postgres, int queryTimeoutSeconds, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var topic = $"{Topics.Transactions}-{id}";
        var deadLetterTopic = $"{Topics.TransactionsDeadLetter}-{id}";

        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build())
        {
            await admin.CreateTopicsAsync(
            [
                new TopicSpecification { Name = topic, NumPartitions = SourcePartitions, ReplicationFactor = 1 },
                new TopicSpecification { Name = deadLetterTopic, NumPartitions = 1, ReplicationFactor = 1 },
            ]);

            // CreateTopics returns when the controller accepted it; the broker's metadata can lag a moment. The monitor
            // treats "topic not found" at startup as a fatal misconfiguration (production topics pre-exist), so wait
            // until both topics are visible with every partition and leader.
            await WaitForTopicsAsync(admin, [(topic, SourcePartitions), (deadLetterTopic, 1)], cancellationToken);
        }

        // A fresh database per test. The monitor creates its tables itself (Development: MigrateAsync).
        var database = $"txnwatch_{id}";
        await using (var connection = new NpgsqlConnection(postgres.GetConnectionString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand($"CREATE DATABASE {database}", connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Database = database,
            Timeout = queryTimeoutSeconds,
            CommandTimeout = queryTimeoutSeconds,
        }.ConnectionString;

        return new TestRun(bootstrapServers, topic, deadLetterTopic, $"aml-monitor-{id}", connectionString);
    }

    private static async Task WaitForTopicsAsync(IAdminClient admin, (string Name, int Partitions)[] topics, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var metadata = admin.GetMetadata(TimeSpan.FromSeconds(10));
            var ready = topics.All(t => metadata.Topics.Any(m =>
                m.Topic == t.Name && m.Error.Code == ErrorCode.NoError && m.Partitions.Count == t.Partitions && m.Partitions.All(p => p.Leader >= 0)));
            if (ready)
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"Topics {string.Join(", ", topics.Select(t => t.Name))} were created but never became visible in metadata.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }
}
