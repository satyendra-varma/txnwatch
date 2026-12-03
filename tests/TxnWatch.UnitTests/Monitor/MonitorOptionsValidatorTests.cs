using TxnWatch.Monitor.Configuration;

namespace TxnWatch.UnitTests.Monitor;

public class MonitorOptionsValidatorTests
{
    private static readonly MonitorOptionsValidator Validator = new();

    /// <summary>Mirrors the Monitor section of src/TxnWatch.Monitor/appsettings.json.</summary>
    internal static MonitorOptions Valid()
    {
        var o = new MonitorOptions();
        foreach (var code in new[] { "KP", "IR", "MM" })
        {
            o.HighRiskCountries.Add(code);
        }

        return o;
    }

    private static string Fails(Action<MonitorOptions> change)
    {
        var options = Valid();
        change(options);

        var result = Validator.Validate(null, options);

        Assert.True(result.Failed);
        return result.FailureMessage;
    }

    [Fact]
    public void Validate_Defaults_Pass() => Assert.True(Validator.Validate(null, Valid()).Succeeded);

    [Fact]
    public void Validate_Defaults_AreTheDocumentedOnes()
    {
        var o = Valid();

        Assert.Equal("127.0.0.1:9092", o.BootstrapServers);
        Assert.Equal("transactions", o.Topic);
        Assert.Equal("transactions.dlq", o.DeadLetterTopic);
        Assert.Equal("aml-monitor", o.GroupId);
        Assert.Equal(MonitorGroupProtocol.Consumer, o.GroupProtocol);
        Assert.Null(o.GroupInstanceId);
        Assert.Null(o.SessionTimeout);
        Assert.Equal(3, o.MaxProcessingAttempts);
        Assert.Equal(TimeSpan.FromSeconds(1), o.OutageInitialBackoff);
        Assert.Equal(TimeSpan.FromSeconds(30), o.OutageMaxBackoff);
        Assert.Equal(TimeSpan.FromSeconds(10), o.StatsInterval);
    }

    [Theory]
    [InlineData("BootstrapServers")]
    [InlineData("Topic")]
    [InlineData("DeadLetterTopic")]
    [InlineData("GroupId")]
    public void Validate_RequiredSettingBlank_Fails(string setting)
    {
        var message = Fails(o =>
        {
            switch (setting)
            {
                case "BootstrapServers": o.BootstrapServers = " "; break;
                case "Topic": o.Topic = ""; break;
                case "DeadLetterTopic": o.DeadLetterTopic = ""; break;
                default: o.GroupId = ""; break;
            }
        });

        Assert.Contains($"{setting} is required", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DeadLetterTopicSameAsTopic_Fails() =>
        Assert.Contains("must differ", Fails(o => o.DeadLetterTopic = o.Topic), StringComparison.Ordinal);

    [Fact]
    public void Validate_UndefinedProtocol_Fails() =>
        Assert.Contains("GroupProtocol", Fails(o => o.GroupProtocol = (MonitorGroupProtocol)7), StringComparison.Ordinal);

    [Fact]
    public void Validate_SessionTimeoutWithConsumerProtocol_Fails() =>
        Assert.Contains("Classic protocol only", Fails(o => o.SessionTimeout = TimeSpan.FromSeconds(45)), StringComparison.Ordinal);

    [Theory]
    [InlineData(6)]
    [InlineData(45)]
    [InlineData(300)]
    public void Validate_SessionTimeoutWithClassicInRange_Passes(int seconds)
    {
        var o = Valid();
        o.GroupProtocol = MonitorGroupProtocol.Classic;
        o.SessionTimeout = TimeSpan.FromSeconds(seconds);

        Assert.True(Validator.Validate(null, o).Succeeded);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(301)]
    public void Validate_SessionTimeoutWithClassicOutOfRange_Fails(int seconds) =>
        Assert.Contains("between 6 seconds", Fails(o =>
        {
            o.GroupProtocol = MonitorGroupProtocol.Classic;
            o.SessionTimeout = TimeSpan.FromSeconds(seconds);
        }), StringComparison.Ordinal);

    [Fact]
    public void Validate_BlankGroupInstanceId_Fails() =>
        Assert.Contains("GroupInstanceId", Fails(o => o.GroupInstanceId = "  "), StringComparison.Ordinal);

    [Fact]
    public void Validate_StaticMembership_Passes()
    {
        var o = Valid();
        o.GroupInstanceId = "monitor-a";

        Assert.True(Validator.Validate(null, o).Succeeded);
    }

    [Fact]
    public void Validate_NoHighRiskCountries_Fails() =>
        Assert.Contains("at least one", Fails(o => o.HighRiskCountries.Clear()), StringComparison.Ordinal);

    [Theory]
    [InlineData("ir")]
    [InlineData("IRN")]
    [InlineData("I1")]
    public void Validate_BadCountryCode_Fails(string code) =>
        Assert.Contains($"'{code}'", Fails(o => o.HighRiskCountries.Add(code)), StringComparison.Ordinal);

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void Validate_AttemptsOutOfRange_Fails(int attempts) =>
        Assert.Contains("MaxProcessingAttempts", Fails(o => o.MaxProcessingAttempts = attempts), StringComparison.Ordinal);

    [Fact]
    public void Validate_BackoffInverted_Fails() =>
        Assert.Contains("OutageMaxBackoff", Fails(o =>
        {
            o.OutageInitialBackoff = TimeSpan.FromSeconds(10);
            o.OutageMaxBackoff = TimeSpan.FromSeconds(5);
        }), StringComparison.Ordinal);

    [Fact]
    public void Validate_BackoffZero_Fails() =>
        Assert.Contains("OutageInitialBackoff", Fails(o => o.OutageInitialBackoff = TimeSpan.Zero), StringComparison.Ordinal);

    [Fact]
    public void Validate_StatsIntervalTooShort_Fails() =>
        Assert.Contains("StatsInterval", Fails(o => o.StatsInterval = TimeSpan.FromMilliseconds(500)), StringComparison.Ordinal);

    [Fact]
    public void Validate_SeveralProblems_ReportsAll()
    {
        var message = Fails(o =>
        {
            o.GroupId = "";
            o.MaxProcessingAttempts = 0;
        });

        Assert.Contains("GroupId", message, StringComparison.Ordinal);
        Assert.Contains("MaxProcessingAttempts", message, StringComparison.Ordinal);
    }
}
