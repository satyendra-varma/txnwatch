using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TxnWatch.Monitor.Processing;
using TxnWatch.Persistence;

namespace TxnWatch.Monitor.Persistence;

/// <summary>
/// Runs before the consumer starts (registered first, and hosted services start in order):
/// <list type="bullet">
/// <item>Development: applies pending migrations (<c>MigrateAsync</c>). EF takes a database lock while it
/// migrates, so two monitors started together don't both apply the same migration.</item>
/// <item>Any other environment: never changes the schema. Pending migrations stop the monitor; a pipeline
/// applies them first with a migration bundle.</item>
/// </list>
/// Waits while PostgreSQL is still starting (transient errors) and stops on anything else (wrong password,
/// no such database), because retrying can't fix configuration.
/// </summary>
internal sealed class DatabaseInitializer(
    IDbContextFactory<TxnWatchDbContext> contextFactory,
    IHostEnvironment environment,
    TimeProvider time,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var delay = FirstDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await InitializeAsync(cancellationToken);
                return;
            }
            catch (Exception ex) when (FailureClassifier.IsTransient(ex) && !cancellationToken.IsCancellationRequested)
            {
                logger.DatabaseNotReady(attempt, delay, ExceptionText.OneLine(ex.GetBaseException().Message));
                await Task.Delay(delay, time, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxDelay.Ticks));
            }
            catch (NpgsqlException ex)
            {
                throw new DatabaseStartupException(
                    $"PostgreSQL refused the monitor: {ex.Message} Check ConnectionStrings:{DatabaseOptions.ConnectionStringName} " +
                    "and the POSTGRES_* values in .env.", ex);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

        if (environment.IsDevelopment())
        {
            // Creates the database if it doesn't exist, then applies whatever is pending, under EF's migration lock.
            await db.Database.MigrateAsync(cancellationToken);
        }
        else
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count > 0)
            {
                throw new DatabaseStartupException(
                    $"{pending.Count} database migration(s) pending ({string.Join(", ", pending)}). Outside Development the monitor " +
                    "never changes the schema itself: apply the migration bundle (dotnet ef migrations bundle) first.");
            }
        }

        var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
        var latest = applied.Count > 0 ? applied[^1] : "none";
        logger.DatabaseReady(environment.EnvironmentName, applied.Count, latest);
    }
}

/// <summary>The database can't be used and waiting won't change that. Program maps it to exit code 2.</summary>
internal sealed class DatabaseStartupException : Exception
{
    public DatabaseStartupException()
    {
    }

    public DatabaseStartupException(string message)
        : base(message)
    {
    }

    public DatabaseStartupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
