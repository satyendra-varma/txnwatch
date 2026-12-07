using TxnWatch.Observability;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Observability;

public class RateLimitedSelfLogTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private static string[] Lines(StringWriter writer) =>
        writer.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void FirstMessage_IsWrittenWithThePrefix_FirstLineOnly_AndMasked()
    {
        var output = new StringWriter();
        var log = new RateLimitedSelfLog(output, new TestClock(TestClock.Fixed.GetUtcNow()), Interval);

        log.Write("Exception while emitting for ACC-000042\r\n   at Some.Stack.Frame()\n   at Another()");

        Assert.Equal(["[Splunk logging] Exception while emitting for ****0042"], Lines(output));
    }

    [Fact]
    public void SecondMessageWithinTheInterval_IsSuppressed()
    {
        var output = new StringWriter();
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var log = new RateLimitedSelfLog(output, clock, Interval);

        log.Write("first");
        clock.Advance(Interval - TimeSpan.FromMilliseconds(1));
        log.Write("second");

        Assert.Equal(["[Splunk logging] first"], Lines(output));
    }

    [Fact]
    public void AfterTheInterval_OneLineSaysHowManyWereSuppressed()
    {
        var output = new StringWriter();
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var log = new RateLimitedSelfLog(output, clock, Interval);

        log.Write("first");
        log.Write("second");
        log.Write("third");
        clock.Advance(Interval);
        log.Write("fourth");

        Assert.Equal(
            ["[Splunk logging] first", "[Splunk logging] fourth (2 similar messages suppressed)"],
            Lines(output));
    }

    [Fact]
    public void AfterTheInterval_WithNothingSuppressed_TheLineHasNoSuffix()
    {
        var output = new StringWriter();
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var log = new RateLimitedSelfLog(output, clock, Interval);

        log.Write("first");
        clock.Advance(Interval);
        log.Write("later");

        Assert.Equal(["[Splunk logging] first", "[Splunk logging] later"], Lines(output));
    }

    [Fact]
    public void TheSuppressedCounterStartsOverAfterEachWrittenLine()
    {
        var output = new StringWriter();
        var clock = new TestClock(TestClock.Fixed.GetUtcNow());
        var log = new RateLimitedSelfLog(output, clock, Interval);

        log.Write("a");
        log.Write("b");
        clock.Advance(Interval);
        log.Write("c");
        clock.Advance(Interval);
        log.Write("d");

        Assert.Equal(
            ["[Splunk logging] a", "[Splunk logging] c (1 similar messages suppressed)", "[Splunk logging] d"],
            Lines(output));
    }

    [Fact]
    public void NonPositiveInterval_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new RateLimitedSelfLog(new StringWriter(), TimeProvider.System, TimeSpan.Zero));
}
