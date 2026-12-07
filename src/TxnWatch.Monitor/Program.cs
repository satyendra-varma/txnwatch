using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using TxnWatch.Monitor;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Persistence;
using TxnWatch.Monitor.Report;
using TxnWatch.Observability;

// Bootstrap logger: catches failures before configuration is read (e.g. invalid appsettings).
Log.Logger = new LoggerConfiguration()
    .Enrich.With<AccountIdMaskingEnricher>()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

// The Splunk sink reports its own failures here: one stderr line a minute at most.
RateLimitedSelfLog.Enable();

var commandLine = CommandLine.Parse(args);
if (commandLine.UnexpectedArguments.Count > 0)
{
    Console.WriteLine($"Unexpected argument '{commandLine.UnexpectedArguments[0]}'.");
    Console.WriteLine("Usage: dotnet run --project src/TxnWatch.Monitor [-- report] [--Section:Key value ...]");
    return 1;
}

try
{
    var builder = Host.CreateApplicationBuilder(commandLine.HostArguments);

    if (commandLine.IsReport)
    {
        // The report prints its own results; logs only for problems.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:MinimumLevel:Default"] = "Warning",
            ["Serilog:MinimumLevel:Override:TxnWatch"] = "Warning",
            ["Serilog:MinimumLevel:Override:Microsoft.Hosting.Lifetime"] = "Warning",
        });
    }

    // Decided once, never throws: a missing token or CA file turns Splunk off (logged below), not the app.
    var splunk = SplunkSinkSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        // Root logger, after the configured enrichers: every sink sees masked account ids.
        .Enrich.With<AccountIdMaskingEnricher>()
        .WriteTo.TxnWatchSplunk(splunk, MonitorServiceCollectionExtensions.ServiceName, builder.Environment.EnvironmentName));

    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = MonitorOptionsValidator.ShutdownTimeout);
    builder.Services.AddMonitor(builder.Configuration);

    if (commandLine.IsReport)
    {
        // No DatabaseInitializer: the report reads, it never migrates.
        builder.Services.AddSingleton(Console.Out);
        builder.Services.AddSingleton<ReportDataSource>();
        builder.Services.AddSingleton<ReportCommand>();
    }
    else
    {
        builder.Services.AddMonitorWorker();
    }

    using var host = builder.Build();
    SplunkLogging.LogDecision(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TxnWatch.Observability"), splunk);

    if (commandLine.IsReport)
    {
        await host.StartAsync(); // runs ValidateOnStart
        var exitCode = await host.Services.GetRequiredService<ReportCommand>().RunAsync(CancellationToken.None);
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
catch (DatabaseStartupException ex)
{
    Log.Fatal("{Reason}", ex.Message);
    return 2;
}
#pragma warning disable CA1031 // Last-resort handler: log anything unexpected, then exit non-zero.
catch (Exception ex)
#pragma warning restore CA1031
{
    Log.Fatal(ex, "Monitor terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
