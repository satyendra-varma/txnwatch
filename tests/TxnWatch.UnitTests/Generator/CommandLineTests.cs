using TxnWatch.Generator.Demo;

namespace TxnWatch.UnitTests.Generator;

public class CommandLineTests
{
    [Fact]
    public void Parse_NoArgs_IsNotDemo()
    {
        var cl = CommandLine.Parse([]);

        Assert.False(cl.IsDemo);
        Assert.Empty(cl.HostArguments);
    }

    [Fact]
    public void Parse_DemoWithScenario_IsDemoWithThatScenario()
    {
        var cl = CommandLine.Parse(["demo", "structuring"]);

        Assert.True(cl.IsDemo);
        Assert.Equal(["structuring"], cl.DemoArguments);
        Assert.Empty(cl.HostArguments);
    }

    [Fact]
    public void Parse_DemoAllWithHostOverrides_SplitsAtFirstDashArgument()
    {
        var cl = CommandLine.Parse(["demo", "all", "--Generator:BootstrapServers", "x:1"]);

        Assert.True(cl.IsDemo);
        Assert.Equal(["all"], cl.DemoArguments);
        Assert.Equal(["--Generator:BootstrapServers", "x:1"], cl.HostArguments);
    }

    [Fact]
    public void Parse_OnlyHostOverrides_IsNotDemo()
    {
        var cl = CommandLine.Parse(["--Generator:Topic", "t"]);

        Assert.False(cl.IsDemo);
        Assert.Equal(["--Generator:Topic", "t"], cl.HostArguments);
    }

    [Fact]
    public void Parse_DemoInUpperCase_IsStillDemo() =>
        Assert.True(CommandLine.Parse(["DEMO"]).IsDemo);
}
