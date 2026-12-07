using System.Text.Json;
using System.Text.RegularExpressions;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// The portal guide quotes the manifest and the script reads it. A renamed role or a changed port must show up here,
/// not as an AADSTS error halfway through someone's sign-in.
/// </summary>
public partial class EntraGuideAndScriptDriftTests
{
    private static readonly string Guide = EntraManifest.ReadRepoFile("docs", "entra", "setup-by-hand.md");

    private static readonly string Script = EntraManifest.ReadRepoFile("scripts", "Setup-Entra.ps1");

    // PowerShell comments: the help block (<# … #>) and whole-line # comments. Their examples may name a port or a scope.
    [GeneratedRegex(@"<#.*?#>", RegexOptions.Singleline)]
    private static partial Regex HelpBlock();

    [GeneratedRegex(@"^\s*#.*$", RegexOptions.Multiline)]
    private static partial Regex LineComment();

    public static TheoryData<string, string> ManifestValues()
    {
        using var manifest = EntraManifest.Load();
        var data = new TheoryData<string, string>();
        foreach (var (path, value) in EntraManifest.Leaves(manifest.RootElement))
        {
            data.Add(path, value);
        }

        return data;
    }

    [Fact]
    public void TheManifestHasTheExpectedShape()
    {
        using var manifest = EntraManifest.Load();
        var root = manifest.RootElement;

        Assert.Equal(2, root.GetProperty("api").GetProperty("appRoles").GetArrayLength());
        Assert.Equal(2, root.GetProperty("users").GetArrayLength());
        Assert.True(root.GetProperty("api").GetProperty("appRoleAssignmentRequired").GetBoolean());
        Assert.StartsWith("TxnWatch", root.GetProperty("api").GetProperty("displayName").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("TxnWatch", root.GetProperty("docs").GetProperty("displayName").GetString(), StringComparison.Ordinal);
        Assert.All(
            root.GetProperty("users").EnumerateArray(),
            u => Assert.StartsWith("txnwatch-", u.GetProperty("upnPrefix").GetString(), StringComparison.Ordinal));
        Assert.True(EntraManifest.Leaves(root).Count > 20);
    }

    [Fact]
    public void TheManifestHoldsNoIdsOrSecrets()
    {
        // Names and values only: a tenant or client id belongs in user-secrets, never in the repo.
        var text = EntraManifest.ReadRepoFile("scripts", "entra", "txnwatch-entra.json");

        Assert.DoesNotMatch(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", text);
        Assert.DoesNotContain("secret\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(ManifestValues))]
    public void EveryManifestValue_AppearsVerbatimInTheGuide(string path, string value)
    {
        Assert.True(Guide.Contains(value, StringComparison.Ordinal), $"docs/entra/setup-by-hand.md doesn't quote {path} = '{value}'");
    }

    [Fact]
    public void TheGuide_GivesTheFullRedirectUri()
    {
        using var manifest = EntraManifest.Load();

        Assert.Contains(EntraManifest.RedirectUri(manifest.RootElement), Guide, StringComparison.Ordinal);
    }

    [Fact]
    public void TheScript_ReadsTheManifest()
    {
        Assert.Contains("txnwatch-entra.json", Script, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ManifestValues))]
    public void TheScript_HardCodesNoManifestName(string path, string value)
    {
        // Short generic words (User, Admin, the token version 2) can't drift on their own; the names can.
        if (value.Length < 6)
        {
            return;
        }

        var code = LineComment().Replace(HelpBlock().Replace(Script, string.Empty), string.Empty);

        Assert.False(
            code.Contains(value, StringComparison.Ordinal),
            $"scripts/Setup-Entra.ps1 hard-codes {path} = '{value}': read it from the manifest instead");
    }

    [Fact]
    public void TheScriptCodeCheck_SeesThroughComments()
    {
        // Guards the comment stripping above: real code survives it.
        var code = LineComment().Replace(HelpBlock().Replace(Script, string.Empty), string.Empty);

        Assert.Contains("$M.api.scope.value", code, StringComparison.Ordinal);
        Assert.DoesNotContain(".EXAMPLE", code, StringComparison.Ordinal);
    }
}
