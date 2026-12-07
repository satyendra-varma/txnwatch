using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace TxnWatch.Api.Health;

/// <summary>
/// Kubernetes-style probes (M6), both anonymous (a probe has no token), both answering only <c>Healthy</c> or
/// <c>Unhealthy</c> with 200 or 503: no exception text, no host names, nothing that helps an attacker map the system.
/// <list type="bullet">
/// <item><c>/health/live</c>: no checks at all. "The process can serve HTTP." A failing liveness probe restarts the pod,
/// so it must not depend on PostgreSQL: a database outage would restart every API pod for nothing.</item>
/// <item><c>/health/ready</c>: <see cref="DatabaseReadyCheck"/>. A failing readiness probe only takes the pod out of the
/// load balancer until the database (or the schema) is back.</item>
/// </list>
/// </summary>
public static class HealthEndpoints
{
    public const string LivePath = "/health/live";

    public const string ReadyPath = "/health/ready";

    public static IServiceCollection AddTxnWatchHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<DatabaseReadyCheck>(DatabaseReadyCheck.Name, tags: [DatabaseReadyCheck.ReadyTag], timeout: DatabaseReadyCheck.Timeout);
        services.AddHostedService<DatabaseSchemaLogger>();
        return services;
    }

    public static IEndpointRouteBuilder MapTxnWatchHealth(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks(LivePath, new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks(ReadyPath, new HealthCheckOptions { Predicate = check => check.Tags.Contains(DatabaseReadyCheck.ReadyTag) }).AllowAnonymous();
        return app;
    }
}
