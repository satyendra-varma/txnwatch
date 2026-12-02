using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;
using TxnWatch.Generator;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Demo;

// Bootstrap logger: catches failures before configuration is read (e.g. invalid appsettings).
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

var commandLine = CommandLine.Parse(args);

try
{
    var builder = Host.CreateApplicationBuilder(commandLine.HostArguments);

    if (commandLine.IsDemo)
    {
        // The demo prints its own results; logs only for problems.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:MinimumLevel:Default"] = "Warning",
            ["Serilog:MinimumLevel:Override:TxnWatch"] = "Warning",
            ["Serilog:MinimumLevel:Override:Microsoft.Hosting.Lifetime"] = "Warning",
        });
    }

    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services));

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
