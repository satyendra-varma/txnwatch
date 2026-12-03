using Microsoft.Extensions.Options;
using Npgsql;

namespace TxnWatch.Monitor.Configuration;

/// <summary>From <c>ConnectionStrings:TxnWatch</c> (env var <c>ConnectionStrings__TxnWatch</c>).</summary>
internal sealed class DatabaseOptions
{
    public const string ConnectionStringName = "TxnWatch";

    public string? ConnectionString { get; set; }
}

internal sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail(
                $"ConnectionStrings:{DatabaseOptions.ConnectionStringName} is required. In Development it comes from appsettings.Development.json; " +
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
