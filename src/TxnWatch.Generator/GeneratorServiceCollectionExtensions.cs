using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Kafka;
using TxnWatch.Generator.Traffic;
using TxnWatch.Observability;

namespace TxnWatch.Generator;

internal static class GeneratorServiceCollectionExtensions
{
    /// <summary>The service name in logs: Splunk's source and the indexed field <c>service</c>.</summary>
    public const string ServiceName = "txnwatch-generator";

    /// <summary>Everything both modes (stream and demo) share: options, validation, clock, producer.</summary>
    public static IServiceCollection AddGeneratorCore(this IServiceCollection services, IConfiguration configuration)
    {
        // Without a listener StartActivity returns null: no TraceId in the headers, the logs or the database.
        TxnWatchTracing.EnsureListening();

        services.AddOptions<GeneratorOptions>()
            .Bind(configuration.GetSection(GeneratorOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<GeneratorOptions>, GeneratorOptionsValidator>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<TransactionProducer>();
        services.AddSingleton<TrafficSource>();
        return services;
    }
}
