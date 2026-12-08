using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using TxnWatch.Api.Alerts;
using TxnWatch.Api.Cqrs;
using TxnWatch.Api.Errors;
using TxnWatch.Api.Health;
using TxnWatch.Api.OpenApi;
using TxnWatch.Api.Security;
using TxnWatch.Observability;
using TxnWatch.Persistence;

namespace TxnWatch.Api;

/// <summary>The API's registrations, shared by Program and the integration tests' host, so tests run the same wiring.</summary>
public static class ApiServiceCollectionExtensions
{
    /// <summary>The service name in logs: Splunk's source and the indexed field <c>service</c>.</summary>
    public const string ServiceName = "txnwatch-api";

    public static WebApplicationBuilder AddTxnWatchApi(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var services = builder.Services;
        var configuration = builder.Configuration;

        // Decided once, never throws: a missing token or CA file turns Splunk off (logged at startup), not the app.
        var splunk = SplunkSinkSettings.FromConfiguration(configuration, builder.Environment.ContentRootPath);
        services.AddSingleton(splunk);

        // preserveStaticLogger: the host builds its own logger and leaves Log.Logger (the bootstrap logger) alone. Several
        // test hosts in one process (WebApplicationFactory) would otherwise race to freeze the one static logger, and
        // Program's final CloseAndFlush would close the logger a running host still uses.
        services.AddSerilog(
            (provider, logger) => logger
                .ReadFrom.Configuration(configuration)
                .ReadFrom.Services(provider)
                // Root logger, after the configured enrichers: every sink sees masked account ids, JWTs and emails.
                .Enrich.With<AccountIdMaskingEnricher>()
                .WriteTo.TxnWatchSplunk(splunk, ServiceName, builder.Environment.EnvironmentName),
            preserveStaticLogger: true);

        services.AddTxnWatchDatabaseOptions(configuration);
        services.AddDbContext<TxnWatchDbContext>((provider, options) => options
            .UseNpgsql(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString)
            // The API mostly reads. The close command doesn't need tracking either (ExecuteUpdate).
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));

        services.AddOptions<AlertsOptions>()
            .Bind(configuration.GetSection(AlertsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AlertsOptions>, AlertsOptionsValidator>();

        services.AddSingleton(TimeProvider.System);
        services.AddEntraJwtBearer(configuration);
        services.AddTxnWatchAuthorization();
        services.AddTxnWatchProblemDetails();
        services.AddTxnWatchHealthChecks();
        services.AddAlertHandlers();

        // Enums travel as their names ("FalsePositive"), and a number in their place is a 400, not a silent cast.
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

        if (builder.Environment.IsDevelopment())
        {
            services.AddTxnWatchOpenApi();
        }

        return builder;
    }
}
