using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;
using TxnWatch.Monitor;
using TxnWatch.Monitor.Persistence;

// Bootstrap logger: catches failures before configuration is read (e.g. invalid appsettings).
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services));

    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
    builder.Services.AddMonitorPersistence(builder.Configuration);

    // Hosted services start in registration order: the schema is ready before anything consumes.
    builder.Services.AddHostedService<DatabaseInitializer>();

    using var host = builder.Build();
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
