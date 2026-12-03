using TxnWatch.Monitor.Configuration;

namespace TxnWatch.UnitTests.Monitor;

public class DatabaseOptionsValidatorTests
{
    private static readonly DatabaseOptionsValidator Validator = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_Missing_FailsNamingTheSettingAndTheEnvVar(string? connectionString)
    {
        var result = Validator.Validate(null, new DatabaseOptions { ConnectionString = connectionString });

        Assert.True(result.Failed);
        Assert.Contains("ConnectionStrings:TxnWatch", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__TxnWatch", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DevelopmentConnectionString_Passes()
    {
        var result = Validator.Validate(null, new DatabaseOptions
        {
            ConnectionString = "Host=127.0.0.1;Port=5435;Database=txnwatch;Username=txnwatch;Password=x;Timeout=5;Command Timeout=15",
        });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_UnknownKeyword_FailsWithoutEchoingThePassword()
    {
        var result = Validator.Validate(null, new DatabaseOptions { ConnectionString = "Host=h;Password=hunter2;Colour=blue" });

        Assert.True(result.Failed);
        Assert.Contains("colour", result.FailureMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", result.FailureMessage, StringComparison.Ordinal);
    }
}
