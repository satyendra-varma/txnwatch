namespace TxnWatch.UnitTests.Support;

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset now;

    public TestClock(DateTimeOffset start) => now = start;

    public static TestClock Fixed { get; } = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}
