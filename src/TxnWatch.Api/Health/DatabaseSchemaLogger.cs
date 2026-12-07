using Microsoft.EntityFrameworkCore;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Health;

/// <summary>
/// One line at startup: the latest applied migration, or a warning naming what's pending. Never applies anything (the API
/// has no MigrateAsync call anywhere) and never blocks startup: an unreachable database is a warning, and /health/ready
/// carries the state from then on.
/// </summary>
internal sealed class DatabaseSchemaLogger(IServiceScopeFactory scopes, ILogger<DatabaseSchemaLogger> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TxnWatchDbContext>();

            var pending = (await db.Database.GetPendingMigrationsAsync(stoppingToken)).ToList();
            if (pending.Count > 0)
            {
                logger.DatabaseSchemaBehind(pending.Count, string.Join(", ", pending));
                return;
            }

            var applied = (await db.Database.GetAppliedMigrationsAsync(stoppingToken)).ToList();
            logger.DatabaseSchemaReady(applied.Count, applied.Count > 0 ? applied[^1] : "none");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down before the check finished: nothing to report.
        }
#pragma warning disable CA1031 // A startup diagnostic must never stop the API; /health/ready reports the state.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.DatabaseSchemaCheckFailed(ex.GetBaseException().Message);
        }
    }
}
