using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace TxnWatch.Persistence;

/// <summary>
/// Used only by the EF tools (<c>dotnet ef migrations add … --project src/TxnWatch.Persistence --startup-project
/// src/TxnWatch.Monitor</c>, <c>migrations bundle</c>). Without it the tools would run the startup project's Program and
/// build the whole host, Kafka consumer included, just to get a DbContext. Reads the appsettings files next to this
/// assembly, i.e. the startup project's output folder (the Monitor's), plus environment variables.
/// </summary>
public sealed class TxnWatchDbContextFactory : IDesignTimeDbContextFactory<TxnWatchDbContext>
{
    public TxnWatchDbContext CreateDbContext(string[] args)
    {
        var folder = Path.GetDirectoryName(typeof(TxnWatchDbContextFactory).Assembly.Location) ?? AppContext.BaseDirectory;
        var configuration = new ConfigurationBuilder()
            .SetBasePath(folder)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var connectionString = configuration.GetConnectionString(DatabaseOptions.ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"No ConnectionStrings:{DatabaseOptions.ConnectionStringName}. Set ConnectionStrings__{DatabaseOptions.ConnectionStringName} for the EF tools.");

        return new TxnWatchDbContext(new DbContextOptionsBuilder<TxnWatchDbContext>().UseNpgsql(connectionString).Options);
    }
}
