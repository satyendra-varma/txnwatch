namespace TxnWatch.Monitor.Consumer;

/// <summary>
/// How long the paused consumer waits before retrying the held message: exponential (initial, 2×, 4×, …), capped,
/// with ±20 % jitter so several monitors that lost the same database don't retry in lockstep. Never above the cap.
/// </summary>
internal sealed class OutageBackoff
{
    private const double Jitter = 0.2;

    private readonly TimeSpan initial;
    private readonly TimeSpan max;
    private readonly Random random;

    public OutageBackoff(TimeSpan initial, TimeSpan max, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initial, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, initial);
        ArgumentNullException.ThrowIfNull(random);

        this.initial = initial;
        this.max = max;
        this.random = random;
    }

    /// <param name="retry">1 for the first retry after the outage began.</param>
    public TimeSpan Delay(int retry)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retry, 1);

        var exponent = Math.Min(retry - 1, 30); // 2^30 × anything positive is far past any cap
        var nominal = Math.Min(initial.TotalMilliseconds * Math.Pow(2, exponent), max.TotalMilliseconds);
        var factor = 1 - Jitter + (random.NextDouble() * 2 * Jitter);
        return TimeSpan.FromMilliseconds(Math.Min(nominal * factor, max.TotalMilliseconds));
    }
}
