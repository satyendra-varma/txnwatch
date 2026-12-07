using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using TxnWatch.Generator;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Demo;
using TxnWatch.Observability;

// Bootstrap logger: catches failures before configuration is read (e.g. invalid appsettings).
Log.Logger = new LoggerConfiguration()
    .Enrich.With<AccountIdMaskingEnricher>()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

// The Splunk sink reports its own failures here: one stderr line a minute at most.
RateLimitedSelfLog.Enable();

var commandLine = CommandLine.Parse(args);

try
{
    var builder = Host.CreateApplicationBuilder(commandLine.HostArguments);

    if (commandLine.IsDemo)
    {
        // The demo prints its own results, so the console shows only problems. Only the console sink is
        // restricted: the minimum level stays, so the demo's events (TransactionProduced) still reach Splunk.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:WriteTo:0:Args:restrictedToMinimumLevel"] = "Warning",
        });
    }

    // Decided once, never throws: a missing token or CA file turns Splunk off (logged below), not the app.
    var splunk = SplunkSinkSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        // Root logger, after the configured enrichers: every sink sees masked account ids.
        .Enrich.With<AccountIdMaskingEnricher>()
        .WriteTo.TxnWatchSplunk(splunk, GeneratorServiceCollectionExtensions.ServiceName, builder.Environment.EnvironmentName));

    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = GeneratorOptionsValidator.ShutdownTimeout);
    builder.Services.AddGeneratorCore(builder.Configuration);

    if (commandLine.IsDemo)
    {
        builder.Services.AddSingleton(Console.Out);
        builder.Services.AddSingleton<DemoCommand>();
    }
    else
    {
        builder.Services.AddHostedService<GeneratorWorker>();
    }

    using var host = builder.Build();
    SplunkLogging.LogDecision(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TxnWatch.Observability"), splunk);

    if (commandLine.IsDemo)
    {
        await host.StartAsync(); // runs ValidateOnStart
        var exitCode = await host.Services.GetRequiredService<DemoCommand>().RunAsync(commandLine.DemoArguments);
        await host.StopAsync();
        return exitCode;
    }

    await host.RunAsync();
    return Environment.ExitCode;
}
catch (OptionsValidationException ex)
{
    Log.Fatal("Invalid configuration:{NewLine}  {Failures}", Environment.NewLine, string.Join(Environment.NewLine + "  ", ex.Failures));
    return 1;
}
#pragma warning disable CA1031 // Last-resort handler: log anything unexpected, then exit non-zero.
catch (Exception ex)
#pragma warning restore CA1031
{
    Log.Fatal(ex, "Generator terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
