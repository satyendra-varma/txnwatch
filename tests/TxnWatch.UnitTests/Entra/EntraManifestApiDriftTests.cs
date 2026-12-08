using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration.UserSecrets;
using TxnWatch.Api.OpenApi;
using TxnWatch.Api.Security;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// The API checks the names Entra writes into a token (scope, roles) and serves the page Entra redirects back to. If the
/// manifest and the code disagree, every sign-in fails (AADSTS50011) or every call is a 403.
/// </summary>
public class EntraManifestApiDriftTests
{
    private static JsonElement Api(JsonDocument manifest) => manifest.RootElement.GetProperty("api");

    [Fact]
    public void TheScope_EqualsTheApiConstant()
    {
        using var manifest = EntraManifest.Load();

        Assert.Equal(TxnWatch.Api.Security.Entra.Scope, Api(manifest).GetProperty("scope").GetProperty("value").GetString());
    }

    [Fact]
    public void TheAppRoles_EqualTheApiConstants()
    {
        using var manifest = EntraManifest.Load();
        var roles = Api(manifest).GetProperty("appRoles").EnumerateArray().Select(r => r.GetProperty("value").GetString()).Order(StringComparer.Ordinal);

        Assert.Equal(
            new[] { TxnWatch.Api.Security.Entra.Roles.Reader, TxnWatch.Api.Security.Entra.Roles.Reviewer }.Order(StringComparer.Ordinal),
            roles);
    }

    [Fact]
    public void EveryTestUser_GetsARoleTheApiKnows()
    {
        using var manifest = EntraManifest.Load();
        var known = new[] { TxnWatch.Api.Security.Entra.Roles.Reader, TxnWatch.Api.Security.Entra.Roles.Reviewer };

        Assert.All(manifest.RootElement.GetProperty("users").EnumerateArray(), u => Assert.Contains(u.GetProperty("role").GetString(), known));
    }

    [Fact]
    public void TheRedirectPath_IsTheDocsPagePath()
    {
        // The docs page pins Scalar's redirect_uri to {scheme}://{host}{ScalarPath} (seen in its authorize request at G2).
        using var manifest = EntraManifest.Load();

        Assert.Equal(DocsPage.ScalarPath, manifest.RootElement.GetProperty("docs").GetProperty("redirectPath").GetString());
    }

    [Fact]
    public void TheApiPort_IsTheLaunchSettingsHttpsPort()
    {
        using var manifest = EntraManifest.Load();
        using var launch = JsonDocument.Parse(EntraManifest.ReadRepoFile("src", "TxnWatch.Api", "Properties", "launchSettings.json"));
        var urls = launch.RootElement.GetProperty("profiles").EnumerateObject()
            .Select(p => p.Value.GetProperty("applicationUrl").GetString()!)
            .SelectMany(u => u.Split(';'))
            .Select(u => new Uri(u))
            .ToList();

        var https = Assert.Single(urls, u => u.Scheme == Uri.UriSchemeHttps);
        Assert.Equal("localhost", https.Host);
        Assert.Equal(manifest.RootElement.GetProperty("apiPort").GetInt32(), https.Port);
    }

    [Fact]
    public void TheUserSecretsId_IsTheApis()
    {
        using var manifest = EntraManifest.Load();
        var attribute = typeof(EntraOptions).Assembly.GetCustomAttribute<UserSecretsIdAttribute>();

        Assert.NotNull(attribute);
        Assert.Equal(manifest.RootElement.GetProperty("userSecretsId").GetString(), attribute.UserSecretsId);
    }

    [Fact]
    public void TheUserSecretKeys_AreTheEntraOptions()
    {
        using var manifest = EntraManifest.Load();
        var keys = manifest.RootElement.GetProperty("userSecrets").EnumerateArray().Select(k => k.GetString());

        Assert.Equal(
            [
                $"{EntraOptions.SectionName}:{nameof(EntraOptions.TenantId)}",
                $"{EntraOptions.SectionName}:{nameof(EntraOptions.ApiClientId)}",
                $"{EntraOptions.SectionName}:{nameof(EntraOptions.DocsClientId)}",
            ],
            keys);
    }
}
