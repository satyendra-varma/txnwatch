using Confluent.Kafka;
using TxnWatch.Kafka;

namespace TxnWatch.UnitTests.Kafka;

public class HeaderExtensionsTests
{
    [Fact]
    public void AddString_ThenGetLastString_RoundTripsUtf8()
    {
        var headers = new Headers().AddString("x-test", "café");

        Assert.Equal("café", headers.GetLastString("x-test"));
        Assert.Equal([0x63, 0x61, 0x66, 0xC3, 0xA9], headers.GetLastBytes("x-test"));
    }

    [Fact]
    public void GetLastString_RepeatedHeader_ReturnsTheLastValue()
    {
        var headers = new Headers().AddString("x-test", "first").AddString("x-test", "second");

        Assert.Equal("second", headers.GetLastString("x-test"));
    }

    [Fact]
    public void GetLastString_MissingHeaderOrNullHeaders_ReturnsNull()
    {
        Assert.Null(new Headers().GetLastString("x-test"));
        Assert.Null(((Headers?)null).GetLastString("x-test"));
    }
}
