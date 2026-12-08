using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// One test class's own migrated database and its own API host, shared by that class's tests (an xUnit class fixture).
/// Starting a host and migrating a database cost about a second each: per test, 170 of them would swamp the shared
/// container. Tests in a class run one after another, so each starts from empty tables and an empty log
/// (<see cref="ResetAsync"/>) and seeds what it needs. Different classes run in parallel, each with its own database.
/// </summary>
public sealed class ApiFixture(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private ApiDatabase? database;
    private ApiFactory? factory;

    internal InfrastructureFixture Infrastructure => infrastructure;

    internal ApiDatabase Db => database ?? throw new InvalidOperationException("Not initialized.");

    internal ApiFactory Factory => factory ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        database = await ApiDatabase.CreateAsync(infrastructure.SharedPostgres, migrate: true, TestContext.Current.CancellationToken);
        factory = new ApiFactory(database.ConnectionString);
        factory.AssertSplunkSinkIsOff();
    }

    /// <summary>Before each test: no alerts, no transactions, no captured log events. (The schema stays.)</summary>
    internal async Task ResetAsync()
    {
        await using var db = Db.NewContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE alerts, transactions", TestContext.Current.CancellationToken);
        Factory.Logs.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (factory is not null)
        {
            await factory.DisposeAsync();
        }

        database?.ClearPool();
    }
}
