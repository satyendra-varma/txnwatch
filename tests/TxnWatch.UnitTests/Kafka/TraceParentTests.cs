using TxnWatch.Kafka;

namespace TxnWatch.UnitTests.Kafka;

public class TraceParentTests
{
    [Fact]
    public void NewRoot_IsW3cVersion00Sampled_AndParsesBack()
    {
        var value = TraceParent.NewRoot();

        Assert.Matches("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$", value);
        Assert.True(TraceParent.TryGetTraceId(value, out var traceId));
        Assert.Equal(value.Substring(3, 32), traceId);
    }

    [Fact]
    public void TryGetTraceId_KnownValue_ReturnsItsTraceId()
    {
        Assert.True(TraceParent.TryGetTraceId("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", out var traceId));
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", traceId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    [InlineData("00-00000000000000000000000000000000-00f067aa0ba902b7-01")] // all-zero trace id is invalid per W3C
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01")] // all-zero span id is invalid
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e473-00f067aa0ba902b7-01")]  // 31 hex digits
    public void TryGetTraceId_Invalid_ReturnsFalse(string? value)
    {
        Assert.False(TraceParent.TryGetTraceId(value, out var traceId));
        Assert.Null(traceId);
    }
}
