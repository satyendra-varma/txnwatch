using TxnWatch.Monitor;

namespace TxnWatch.UnitTests.Monitor;

public class MonitorCommandLineTests
{
    [Fact]
    public void Parse_NoArgs_IsTheMonitor()
    {
        var cl = CommandLine.Parse([]);

        Assert.False(cl.IsReport);
        Assert.Empty(cl.HostArguments);
        Assert.Empty(cl.UnexpectedArguments);
    }

    [Fact]
    public void Parse_ConfigOverridesOnly_IsTheMonitorWithThoseOverrides()
    {
        var cl = CommandLine.Parse(["--Monitor:GroupProtocol", "Classic"]);

        Assert.False(cl.IsReport);
        Assert.Equal(["--Monitor:GroupProtocol", "Classic"], cl.HostArguments);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("REPORT")]
    public void Parse_Report_IsTheReport(string verb)
    {
        var cl = CommandLine.Parse([verb]);

        Assert.True(cl.IsReport);
        Assert.Empty(cl.HostArguments);
        Assert.Empty(cl.UnexpectedArguments);
    }

    [Fact]
    public void Parse_ReportWithOverrides_PassesThemToTheHost()
    {
        var cl = CommandLine.Parse(["report", "--Monitor:BootstrapServers", "127.0.0.1:9093"]);

        Assert.True(cl.IsReport);
        Assert.Equal(["--Monitor:BootstrapServers", "127.0.0.1:9093"], cl.HostArguments);
    }

    [Fact]
    public void Parse_ReportWithExtraWords_ReportsThemAsUnexpected()
    {
        var cl = CommandLine.Parse(["report", "now", "--x", "1"]);

        Assert.Equal(["now"], cl.UnexpectedArguments);
        Assert.Equal(["--x", "1"], cl.HostArguments);
    }
}
