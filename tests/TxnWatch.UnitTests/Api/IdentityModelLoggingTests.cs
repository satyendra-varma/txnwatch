using Microsoft.IdentityModel.Logging;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// IdentityModel can put personal data (names, claims) and whole tokens into its exception messages when told to. Both
/// switches stay off: nothing in the API turns them on, and this test fails the day something does.
/// </summary>
public class IdentityModelLoggingTests
{
    [Fact]
    public void ShowPII_IsOff() => Assert.False(IdentityModelEventSource.ShowPII);

    [Fact]
    public void LogCompleteSecurityArtifact_IsOff() => Assert.False(IdentityModelEventSource.LogCompleteSecurityArtifact);
}
