using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>An in-memory Serilog sink: the events exactly as a real sink (console, Splunk) would receive them.</summary>
internal sealed class CapturingSink : ILogEventSink
{
    public List<LogEvent> Events { get; } = [];

    public void Emit(LogEvent logEvent) => Events.Add(logEvent);
}

/// <summary>
/// The real pipeline the apps use: Microsoft.Extensions.Logging, Serilog.Extensions.Logging (scopes, EventId,
/// Activity), the account-id masking enricher on the root logger, and a capturing sink.
/// </summary>
internal sealed class MelPipeline : IDisposable
{
    private readonly Serilog.Core.Logger serilog;
    private readonly SerilogLoggerFactory factory;

    public MelPipeline(bool withMasking = true)
    {
        var configuration = new LoggerConfiguration().MinimumLevel.Verbose();
        if (withMasking)
        {
            configuration = configuration.Enrich.With<AccountIdMaskingEnricher>();
        }

        serilog = configuration.WriteTo.Sink(Sink).CreateLogger();
        factory = new SerilogLoggerFactory(serilog);
        Logger = factory.CreateLogger("TxnWatch.Tests");
    }

    public CapturingSink Sink { get; } = new();

    public Microsoft.Extensions.Logging.ILogger Logger { get; }

    /// <summary>Writes through the real MEL logger. Tests pass ad-hoc templates, so the logging analyzers don't apply.</summary>
    public void Write(LogLevel level, string template, params object?[] args)
    {
#pragma warning disable CA1848, CA1873, CA2254
        Logger.Log(level, template, args);
#pragma warning restore CA1848, CA1873, CA2254
    }

    public void Dispose()
    {
        factory.Dispose();
        serilog.Dispose();
    }
}
