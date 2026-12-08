using Microsoft.Extensions.Configuration;
using TxnWatch.Generator.Configuration;
using TxnWatch.Monitor.Configuration;
using TxnWatch.Persistence;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>
/// The shipped appsettings.json files, read from the source tree: they must bind, validate, and agree with each other.
/// The generator injects high-risk-country scenarios from its list; the monitor detects from its own. If the lists
/// drifted apart, the demo would silently miss (or invent) alerts.
/// </summary>
public class AppSettingsTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TxnWatch.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("TxnWatch.slnx not found above " + AppContext.BaseDirectory);
    }

    private static IConfiguration Load(string project) => new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(RepoRoot(), "src", project, "appsettings.json"), optional: false)
        .Build();

    private static MonitorOptions MonitorOptionsFromFile()
    {
        var options = new MonitorOptions();
        Load("TxnWatch.Monitor").GetSection(MonitorOptions.SectionName).Bind(options);
        return options;
    }

    [Fact]
    public void HighRiskCountries_MonitorAndGenerator_AreTheSameList()
    {
        var generator = new GeneratorOptions();
        Load("TxnWatch.Generator").GetSection(GeneratorOptions.SectionName).Bind(generator);

        var monitor = MonitorOptionsFromFile();

        Assert.NotEmpty(monitor.HighRiskCountries);
        Assert.Equal(generator.HighRiskCountries.Order(), monitor.HighRiskCountries.Order());
    }

    [Fact]
    public void MonitorAppSettings_BindAndValidate()
    {
        var options = MonitorOptionsFromFile();

        var result = new MonitorOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, result.FailureMessage);
        Assert.Equal(MonitorGroupProtocol.Consumer, options.GroupProtocol);
        Assert.Equal("aml-monitor", options.GroupId);
    }

    [Fact]
    public void MonitorAppSettings_HaveNoConnectionString()
    {
        // The dev connection string lives in appsettings.Development.json; any other environment must supply it.
        Assert.Null(Load("TxnWatch.Monitor").GetConnectionString(DatabaseOptions.ConnectionStringName));
    }
}
