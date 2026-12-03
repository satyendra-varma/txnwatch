using Xunit.Sdk;

namespace TxnWatch.IntegrationTests;

/// <summary>Polling with a deadline instead of fixed sleeps. A timeout says what was awaited and the last thing seen.</summary>
internal static class Wait
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(90);

    /// <summary>Calls <paramref name="observe"/> until <paramref name="isDone"/> accepts what it returns.</summary>
    public static async Task<T> UntilAsync<T>(
        string what,
        Func<Task<T>> observe,
        Func<T, bool> isDone,
        Func<T, string> describe,
        Func<string>? context = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var limit = timeout ?? Default;
        var deadline = DateTime.UtcNow + limit;
        T last;
        string? lastError = null;
        while (true)
        {
            try
            {
                last = await observe();
                lastError = null;
                if (isDone(last))
                {
                    return last;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not XunitException)
            {
                // A probe can fail while the system is busy or changing (e.g. a database that is being paused); keep trying.
                last = default!;
                lastError = $"{ex.GetType().Name}: {ex.Message}";
            }

            if (DateTime.UtcNow > deadline)
            {
                var observed = lastError ?? describe(last);
                throw new XunitException(
                    $"Timed out after {limit.TotalSeconds:0} s waiting for: {what}.{Environment.NewLine}Last observed: {observed}" +
                    (context is null ? string.Empty : $"{Environment.NewLine}Recent monitor warnings/errors:{Environment.NewLine}{context()}"));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    /// <summary>Probes every 0.5 s for <paramref name="duration"/>; <paramref name="violation"/> returns a description of what is wrong, or null while all is well.</summary>
    public static async Task HoldsForAsync(string what, Func<Task<string?>> violation, TimeSpan duration, CancellationToken cancellationToken)
    {
        var end = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < end)
        {
            if (await violation() is { } problem)
            {
                throw new XunitException($"Expected {what} for {duration.TotalSeconds:0} s, but: {problem}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }
}
