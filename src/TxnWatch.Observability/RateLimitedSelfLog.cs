using Serilog.Debugging;

namespace TxnWatch.Observability;

/// <summary>
/// Serilog's SelfLog is where a sink reports its own failures (Splunk unreachable, HTTP 403, a dropped batch). It is
/// off by default, so without this a broken Splunk connection would be silent. Turned on as-is, it would print a
/// stack trace every few seconds for as long as Splunk is down. So: one line, the first line of the message only,
/// prefixed <c>[Splunk logging]</c>, at most once per interval; the next line says how many were suppressed.
/// Written to stderr: it's about the logging pipeline, not the app.
/// </summary>
public sealed class RateLimitedSelfLog
{
    public const string Prefix = "[Splunk logging]";

    private readonly TextWriter output;
    private readonly TimeProvider time;
    private readonly TimeSpan interval;
    private readonly Lock gate = new();
    private DateTimeOffset? lastWritten;
    private int suppressed;

    public RateLimitedSelfLog(TextWriter output, TimeProvider time, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        this.output = output;
        this.time = time;
        this.interval = interval;
    }

    /// <summary>Routes Serilog's SelfLog through a limiter writing to stderr, at most one line a minute.</summary>
    public static void Enable() =>
        SelfLog.Enable(new RateLimitedSelfLog(Console.Error, TimeProvider.System, TimeSpan.FromMinutes(1)).Write);

    public void Write(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var firstLine = message.AsSpan();
        var end = firstLine.IndexOfAny('\r', '\n');
        if (end >= 0)
        {
            firstLine = firstLine[..end];
        }

        string line;
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (lastWritten is { } last && now - last < interval)
            {
                suppressed++;
                return;
            }

            line = suppressed == 0
                ? $"{Prefix} {AccountIdMasking.MaskText(firstLine.ToString())}"
                : $"{Prefix} {AccountIdMasking.MaskText(firstLine.ToString())} ({suppressed} similar messages suppressed)";
            lastWritten = now;
            suppressed = 0;
        }

        output.WriteLine(line);
        output.Flush();
    }
}
