using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Health;

/// <summary>
/// Ready = PostgreSQL answers and the schema is current. The schema is part of "ready" because the API never migrates
/// (the Monitor owns the schema): while a migration is pending, the API's queries may name columns that don't exist yet,
/// so it must refuse traffic (Kubernetes takes an unready pod out of the Service) rather than fail requests.
/// </summary>
internal sealed class DatabaseReadyCheck(TxnWatchDbContext db) : IHealthCheck
{
    public const string Name = "database";

    public const string ReadyTag = "ready";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return HealthCheckResult.Unhealthy("PostgreSQL does not answer");
        }

        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        return pending.Count == 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"{pending.Count} migration(s) pending");
    }
}
