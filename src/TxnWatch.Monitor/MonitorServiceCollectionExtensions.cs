using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using TxnWatch.Domain.Rules;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Consumer;
using TxnWatch.Monitor.Persistence;
using TxnWatch.Monitor.Processing;
using TxnWatch.Observability;

namespace TxnWatch.Monitor;

/// <summary>
/// The monitor's registrations, shared by Program and the integration tests, so tests run the same wiring.
/// </summary>
internal static class MonitorServiceCollectionExtensions
{
    /// <summary>The service name in logs: Splunk's source and the indexed field <c>service</c>.</summary>
    public const string ServiceName = "txnwatch-monitor";

    /// <summary>Retries inside one processing attempt: 3 retries after the first try, 0.5 s → 1 s → 2 s, with jitter.</summary>
    internal const int DatabaseRetries = 3;

    internal static readonly TimeSpan DatabaseRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Connection string (validated at startup) and a DbContext factory: one context per unit of work.</summary>
    public static IServiceCollection AddMonitorPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Configure(o => o.ConnectionString = configuration.GetConnectionString(DatabaseOptions.ConnectionStringName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        services.AddDbContextFactory<MonitorDbContext>((provider, builder) =>
            builder.UseNpgsql(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>Everything the monitor needs except the hosted services: options, rules, processing, DLQ, stats.</summary>
    public static IServiceCollection AddMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        // Without a listener StartActivity returns null: no TraceId in the logs or the database.
        TxnWatchTracing.EnsureListening();

        services.AddMonitorPersistence(configuration);

        services.AddOptions<MonitorOptions>()
            .Bind(configuration.GetSection(MonitorOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MonitorOptions>, MonitorOptionsValidator>();

        services.AddSingleton(provider =>
            AmlRuleEngine.CreateDefault(provider.GetRequiredService<IOptions<MonitorOptions>>().Value.HighRiskCountries));

        services.AddResiliencePipeline(TransactionProcessor.PipelineName, (builder, context) =>
        {
            var logger = context.ServiceProvider.GetRequiredService<ILogger<TransactionProcessor>>();
            builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(ex => ex is not OperationCanceledException && FailureClassifier.IsTransient(ex)),
                MaxRetryAttempts = DatabaseRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = DatabaseRetryDelay,
                OnRetry = args =>
                {
                    var error = args.Outcome.Exception is { } ex ? ExceptionText.Describe(ex) : "no exception";
                    logger.DatabaseRetry(args.AttemptNumber + 1, args.RetryDelay, error);
                    return default;
                },
            });
        });

        services.AddSingleton<TransactionProcessor>();
        services.AddSingleton<DeadLetterPublisher>();
        services.AddSingleton<MonitorStats>();
        services.AddSingleton<MessageHandler>();
        services.AddSingleton(provider =>
        {
            var o = provider.GetRequiredService<IOptions<MonitorOptions>>().Value;
            return new OutageBackoff(o.OutageInitialBackoff, o.OutageMaxBackoff, Random.Shared);
        });

        return services;
    }

    /// <summary>The long-running parts. Hosted services start in registration order: the schema is ready before anything consumes.</summary>
    public static IServiceCollection AddMonitorWorker(this IServiceCollection services)
    {
        services.AddHostedService<DatabaseInitializer>();
        services.AddHostedService<MonitorWorker>();
        return services;
    }
}
