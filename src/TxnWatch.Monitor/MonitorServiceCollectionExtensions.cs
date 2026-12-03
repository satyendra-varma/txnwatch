using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Persistence;

namespace TxnWatch.Monitor;

internal static class MonitorServiceCollectionExtensions
{
    /// <summary>Connection string (validated at startup) and a DbContext factory: one context per unit of work.</summary>
    public static IServiceCollection AddMonitorPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Configure(o => o.ConnectionString = configuration.GetConnectionString(DatabaseOptions.ConnectionStringName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        services.AddDbContextFactory<MonitorDbContext>((provider, builder) =>
            builder.UseNpgsql(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString));

        services.AddSingleton(TimeProvider.System);
        return services;
    }
}
