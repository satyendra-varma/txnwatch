using System.Diagnostics;
using Confluent.Kafka;
using TxnWatch.Contracts;
using TxnWatch.Kafka;

namespace TxnWatch.UnitTests.Kafka;

public class TraceContextTests
{
    [Fact]
    public void Inject_ThenExtract_GivesBackTheActivitysContext()
    {
        using var activity = new Activity("publish transactions").SetIdFormat(ActivityIdFormat.W3C);
        activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        activity.Start();
        var headers = new Headers();

        Assert.True(TraceContext.Inject(activity, headers));
        Assert.True(TraceContext.TryExtract(headers, out var context));

        Assert.Matches("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$", headers.GetLastString(MessageHeaders.TraceParent));
        Assert.Equal(activity.TraceId, context.TraceId);
        Assert.Equal(activity.SpanId, context.SpanId);
        Assert.Equal(ActivityTraceFlags.Recorded, context.TraceFlags);
        Assert.True(context.IsRemote);
    }

    [Fact]
    public void Inject_NoActivity_WritesNothing()
    {
        var headers = new Headers();

        Assert.False(TraceContext.Inject(null, headers));
        Assert.Empty(headers);
    }

    [Fact]
    public void TryExtract_KnownValue_ReturnsItsIds()
    {
        var headers = new Headers().AddString(MessageHeaders.TraceParent, "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");

        Assert.True(TraceContext.TryExtract(headers, out var context));
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context.TraceId.ToHexString());
        Assert.Equal("00f067aa0ba902b7", context.SpanId.ToHexString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    [InlineData("00-00000000000000000000000000000000-00f067aa0ba902b7-01")] // all-zero trace id is invalid per W3C
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01")] // all-zero span id is invalid
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e473-00f067aa0ba902b7-01")]  // 31 hex digits
    public void TryExtract_Garbled_ReturnsFalse(string value)
    {
        var headers = new Headers().AddString(MessageHeaders.TraceParent, value);

        Assert.False(TraceContext.TryExtract(headers, out var context));
        Assert.Equal(default, context);
    }

    [Fact]
    public void TryExtract_NoHeader_ReturnsFalse()
    {
        Assert.False(TraceContext.TryExtract(null, out _));
        Assert.False(TraceContext.TryExtract(new Headers().AddString(MessageHeaders.DemoScenario, "none"), out _));
    }
}
