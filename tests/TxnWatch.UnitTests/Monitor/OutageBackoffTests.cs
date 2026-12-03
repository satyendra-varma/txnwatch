using TxnWatch.Monitor.Consumer;

namespace TxnWatch.UnitTests.Monitor;

public class OutageBackoffTests
{
    private static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(30);

    /// <summary>Deterministic jitter: 0 gives the lowest factor (0.8), just under 1 the highest (1.2).</summary>
    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    [Theory]
    [InlineData(1, 1_000)]
    [InlineData(2, 2_000)]
    [InlineData(3, 4_000)]
    [InlineData(4, 8_000)]
    [InlineData(5, 16_000)]
    [InlineData(6, 30_000)] // 32 s capped
    [InlineData(50, 30_000)]
    [InlineData(int.MaxValue, 30_000)]
    public void Delay_WithoutJitter_DoublesUpToTheCap(int retry, int expectedMs)
    {
        var backoff = new OutageBackoff(Initial, Max, new FixedRandom(0.5)); // factor exactly 1

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), backoff.Delay(retry));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void Delay_Jitter_StaysWithinTwentyPercentAndNeverAboveTheCap(int retry)
    {
        var nominal = Math.Min(Initial.TotalMilliseconds * Math.Pow(2, retry - 1), Max.TotalMilliseconds);

        var low = new OutageBackoff(Initial, Max, new FixedRandom(0.0)).Delay(retry);
        var high = new OutageBackoff(Initial, Max, new FixedRandom(0.999_999)).Delay(retry);

        Assert.Equal(nominal * 0.8, low.TotalMilliseconds, precision: 3);
        Assert.InRange(high.TotalMilliseconds, nominal, Math.Min(nominal * 1.2, Max.TotalMilliseconds));
        Assert.True(high <= Max);
    }

    [Fact]
    public void Delay_RandomJitter_AlwaysWithinBounds()
    {
        var backoff = new OutageBackoff(Initial, Max, new Random(42));

        for (var retry = 1; retry <= 40; retry++)
        {
            var nominal = Math.Min(Initial.TotalMilliseconds * Math.Pow(2, retry - 1), Max.TotalMilliseconds);
            var delay = backoff.Delay(retry);

            Assert.InRange(delay.TotalMilliseconds, nominal * 0.8, Math.Min(nominal * 1.2, Max.TotalMilliseconds));
        }
    }

    [Fact]
    public void Delay_RetryBelowOne_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutageBackoff(Initial, Max, new Random(1)).Delay(0));

    [Fact]
    public void Constructor_InvalidBounds_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutageBackoff(TimeSpan.Zero, Max, new Random(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutageBackoff(Max, Initial, new Random(1)));
    }
}
