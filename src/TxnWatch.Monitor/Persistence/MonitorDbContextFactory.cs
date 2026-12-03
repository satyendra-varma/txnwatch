using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using TxnWatch.Monitor.Configuration;

namespace TxnWatch.Monitor.Persistence;

/// <summary>
/// Used only by the EF tools (<c>dotnet ef migrations add</c>, <c>migrations bundle</c>). Without it the tools
/// would run Program and build the whole host, Kafka consumer included, just to get a DbContext.
/// Reads the same appsettings files the app does (copied next to the assembly) plus environment variables.
/// </summary>
internal sealed class MonitorDbContextFactory : IDesignTimeDbContextFactory<MonitorDbContext>
{
    public MonitorDbContext CreateDbContext(string[] args)
    {
        var folder = Path.GetDirectoryName(typeof(MonitorDbContextFactory).Assembly.Location) ?? AppContext.BaseDirectory;
        var configuration = new ConfigurationBuilder()
            .SetBasePath(folder)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var connectionString = configuration.GetConnectionString(DatabaseOptions.ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"No ConnectionStrings:{DatabaseOptions.ConnectionStringName}. Set ConnectionStrings__{DatabaseOptions.ConnectionStringName} for the EF tools.");

        return new MonitorDbContext(new DbContextOptionsBuilder<MonitorDbContext>().UseNpgsql(connectionString).Options);
    }
}
