using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TxnWatch.Monitor;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Monitor.Consumer;
using TxnWatch.Monitor.Persistence;
using TxnWatch.Monitor.Processing;
using TxnWatch.Persistence;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// The monitor, in this process, with exactly Program's registrations (<c>AddMonitor</c>, <c>AddMonitorWorker</c>) in a
/// generic host in the Development environment, so DatabaseInitializer applies the EF migration to the test's database.
/// Only configuration differs: an in-memory collection pointing at the test's topics, group and database, and short
/// outage/stats intervals.
/// </summary>
internal sealed class MonitorHarness : IAsyncDisposable
{
    private readonly IHost host;
    private bool started;
    private bool stopped;

    private MonitorHarness(IHost host, LogCapture logs)
    {
        this.host = host;
        Logs = logs;
    }

    /// <summary>Warnings and errors the host logged: the context a failed wait should show.</summary>
    public LogCapture Logs { get; }

    public IServiceProvider Services => host.Services;

    public MonitorStats Stats => host.Services.GetRequiredService<MonitorStats>();

    public MonitorOptions Settings => host.Services.GetRequiredService<IOptions<MonitorOptions>>().Value;

    public IDbContextFactory<TxnWatchDbContext> Db => host.Services.GetRequiredService<IDbContextFactory<TxnWatchDbContext>>();

    /// <param name="runConsumer">False: only the database initializer runs (for tests that call the processor directly).</param>
    public static MonitorHarness Create(TestRun run, bool runConsumer = true)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Development,
            ContentRootPath = AppContext.BaseDirectory,
        });

        var logs = new LogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<LogCapture>("TxnWatch", LogLevel.Debug);

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:TxnWatch"] = run.ConnectionString,
            ["Monitor:BootstrapServers"] = run.BootstrapServers,
            ["Monitor:Topic"] = run.Topic,
            ["Monitor:DeadLetterTopic"] = run.DeadLetterTopic,
            ["Monitor:GroupId"] = run.GroupId,
            ["Monitor:HighRiskCountries:0"] = "KP",
            ["Monitor:HighRiskCountries:1"] = "IR",
            ["Monitor:HighRiskCountries:2"] = "MM",
            ["Monitor:OutageInitialBackoff"] = "00:00:01",
            ["Monitor:OutageMaxBackoff"] = "00:00:03",
            ["Monitor:StatsInterval"] = "00:00:01",
        });

        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = MonitorOptionsValidator.ShutdownTimeout);
        builder.Services.AddMonitor(builder.Configuration);
        if (runConsumer)
        {
            builder.Services.AddMonitorWorker();
        }
        else
        {
            builder.Services.AddHostedService<DatabaseInitializer>();
        }

        return new MonitorHarness(builder.Build(), logs);
    }

    /// <summary>Validates options, migrates the database, starts the consumer thread (group join continues in the background).</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await host.StartAsync(cancellationToken);
        started = true;
    }

    /// <summary>Graceful stop: the consumer commits stored offsets and leaves the group (what Ctrl+C does).</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (started && !stopped)
        {
            stopped = true;
            await host.StopAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        finally
        {
            host.Dispose();
        }
    }

    /// <summary>A context outside the host's own use, for reading what the monitor wrote.</summary>
    public static TxnWatchDbContext OpenContext(TestRun run) =>
        new(new DbContextOptionsBuilder<TxnWatchDbContext>().UseNpgsql(run.ConnectionString).Options);
}

/// <summary>
/// Keeps the last warnings and errors the host logged, so a timed-out wait can say what the monitor was complaining
/// about, and every Debug-or-above event of the monitor's own (TxnWatch.*) with its structured values, so a test can
/// see which code path ran (e.g. event 3505, "Newly assigned [..] paused until the outage ends").
/// </summary>
internal sealed class LogCapture : ILoggerProvider
{
    private const int Capacity = 25;
    private readonly ConcurrentQueue<string> lines = new();
    private readonly ConcurrentQueue<LogEvent> events = new();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, this);

    public void Dispose()
    {
    }

    public string Recent() => lines.IsEmpty ? "(no warnings or errors logged)" : string.Join(Environment.NewLine, lines);

    /// <summary>The monitor's events with these ids, oldest first.</summary>
    public List<LogEvent> Events(params int[] eventIds) => events.Where(e => eventIds.Contains(e.Id)).ToList();

    private void Add(string line)
    {
        lines.Enqueue(line);
        while (lines.Count > Capacity && lines.TryDequeue(out _))
        {
        }
    }

    private sealed class CaptureLogger(string category, LogCapture owner) : ILogger
    {
        private readonly bool isMonitor = category.StartsWith("TxnWatch.", StringComparison.Ordinal);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning || (isMonitor && logLevel >= LogLevel.Debug);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var text = formatter(state, exception);
            if (isMonitor && eventId.Id != 0)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? pairs.GroupBy(p => p.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal)
                    : [];
                owner.events.Enqueue(new LogEvent(eventId.Id, text, values));
            }

            if (logLevel >= LogLevel.Warning)
            {
                var shortCategory = category[(category.LastIndexOf('.') + 1)..];
                owner.Add($"[{logLevel}] {shortCategory}: {text}{(exception is null ? string.Empty : " | " + exception.GetType().Name + ": " + exception.Message)}");
            }
        }
    }
}

/// <summary>One monitor log event: its id, rendered text and structured values (e.g. "Owned" → "0,2").</summary>
internal sealed record LogEvent(int Id, string Text, IReadOnlyDictionary<string, object?> Values)
{
    /// <summary>A partition list value as the monitor formats it ("0,2"), parsed; empty for "".</summary>
    public List<int> Partitions(string name) =>
        Values.TryGetValue(name, out var value) && value is string { Length: > 0 } text
            ? text.Split(',').Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToList()
            : [];
}
