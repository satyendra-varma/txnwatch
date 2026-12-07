using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using TxnWatch.Observability;
using Xunit;

[assembly: AssemblyFixture(typeof(TxnWatch.IntegrationTests.InfrastructureFixture))]

namespace TxnWatch.IntegrationTests;

/// <summary>
/// One Kafka container and one PostgreSQL container for the whole assembly (xUnit v3 assembly fixture).
/// Starting a broker takes several seconds and a tight disk holds one copy of each image, so the monitor tests
/// share them and isolate themselves instead: every test gets its own topics, consumer group and database
/// (see <see cref="TestRun"/>), which is also how a real deployment isolates tenants on a shared cluster.
/// <para>
/// An assembly fixture rather than a collection fixture because several test classes use it and a collection
/// would serialize them. The one test that pauses PostgreSQL does not use the shared PostgreSQL container: it
/// starts a private one (<see cref="StartPrivatePostgresAsync"/>), so it can't freeze other tests' databases.
/// </para>
/// </summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    private readonly KafkaContainer kafka = new KafkaBuilder(ComposeImages.Kafka)
        .WithEnvironment("KAFKA_AUTO_CREATE_TOPICS_ENABLE", "false") // as in docker-compose: topics are provisioned
        .Build();

    private readonly PostgreSqlContainer postgres = CreatePostgres();

    public string BootstrapServers => kafka.GetBootstrapAddress();

    internal PostgreSqlContainer SharedPostgres => postgres;

    public async ValueTask InitializeAsync()
    {
        // The apps register the ActivityListener in AddGeneratorCore and AddMonitor. Tests that construct the
        // producer directly (DemoTraffic, KafkaRoundTripTests) rely on this call: without a listener there is no
        // Activity, so no traceparent header and no TraceId.
        TxnWatchTracing.EnsureListening();
        await Task.WhenAll(kafka.StartAsync(), postgres.StartAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await kafka.DisposeAsync();
        await postgres.DisposeAsync();
    }

    /// <summary>A PostgreSQL container only the caller uses, so it may be paused. The caller disposes it.</summary>
    internal static async Task<PostgreSqlContainer> StartPrivatePostgresAsync(CancellationToken cancellationToken)
    {
        var container = CreatePostgres();
        await container.StartAsync(cancellationToken);
        return container;
    }

    private static PostgreSqlContainer CreatePostgres() => new PostgreSqlBuilder(ComposeImages.Postgres).Build();
}
