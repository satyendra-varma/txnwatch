using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace TxnWatch.Persistence;

/// <summary>From <c>ConnectionStrings:TxnWatch</c> (env var <c>ConnectionStrings__TxnWatch</c>). Shared by every app.</summary>
public sealed class DatabaseOptions
{
    public const string ConnectionStringName = "TxnWatch";

    public string? ConnectionString { get; set; }
}

public sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(
                $"ConnectionStrings:{DatabaseOptions.ConnectionStringName} is required. In Development it comes from the app's appsettings.Development.json; " +
                $"elsewhere set the ConnectionStrings__{DatabaseOptions.ConnectionStringName} environment variable.");
        }

        try
        {
            _ = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        }
        catch (ArgumentException ex)
        {
            // The message names the bad keyword; the connection string itself is never echoed (it may hold a password).
            return ValidateOptionsResult.Fail($"ConnectionStrings:{DatabaseOptions.ConnectionStringName} is not a valid PostgreSQL connection string: {ex.Message}");
        }

        return ValidateOptionsResult.Success;
    }
}

public static class DatabaseServiceCollectionExtensions
{
    /// <summary>
    /// The validated connection-string options, checked at startup. Each app then registers its own context lifetime:
    /// the monitor a factory (one context per unit of work), the API a scoped context (one per request).
    /// </summary>
    public static IServiceCollection AddTxnWatchDatabaseOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<DatabaseOptions>()
            .Configure(o => o.ConnectionString = configuration.GetConnectionString(DatabaseOptions.ConnectionStringName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();
        return services;
    }
}
