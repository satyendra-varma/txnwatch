using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Security;

namespace TxnWatch.UnitTests.Api;

/// <summary>Startup validation of the <c>Entra</c> section: a missing or placeholder id stops the API with the fix in the message.</summary>
public class EntraOptionsTests
{
    private const string Tenant = "f0000000-0000-4000-8000-000000000001";
    private const string Api = "f0000000-0000-4000-8000-000000000002";
    private const string Docs = "f0000000-0000-4000-8000-000000000003";
    private const string Placeholder = "<user-secrets Entra:TenantId: run scripts/Setup-Entra.ps1 -WriteUserSecrets>";

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "TxnWatch.Api.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ValidateOptionsResult Validate(EntraOptions options, string environment = "Production") =>
        new EntraOptionsValidator(new FakeEnvironment(environment)).Validate(null, options);

    private static EntraOptions Valid() => new() { TenantId = Tenant, ApiClientId = Api, DocsClientId = Docs };

    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    [InlineData("Development")]
    public void ValidIds_Pass(string environment) => Assert.True(Validate(Valid(), environment).Succeeded);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(Placeholder)]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void ATenantIdThatIsNotARealGuid_Fails_WithTheSetupHint(string? tenant)
    {
        var result = Validate(new EntraOptions { TenantId = tenant, ApiClientId = Api, DocsClientId = Docs });

        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures!);
        Assert.Contains("Entra:TenantId must be a GUID", failure, StringComparison.Ordinal);
        Assert.Contains("scripts/Setup-Entra.ps1 -WriteUserSecrets", failure, StringComparison.Ordinal);
        Assert.Contains("Entra__TenantId", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Placeholder)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void AnApiClientIdThatIsNotARealGuid_Fails(string? api)
    {
        var result = Validate(new EntraOptions { TenantId = Tenant, ApiClientId = api, DocsClientId = Docs });

        var failure = Assert.Single(result.Failures!);
        Assert.Contains("Entra:ApiClientId must be a GUID", failure, StringComparison.Ordinal);
        Assert.Contains("Setup-Entra.ps1 -WriteUserSecrets", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePlaceholderValue_IsNotEchoedInTheMessage()
    {
        var result = Validate(new EntraOptions { TenantId = Placeholder, ApiClientId = Api });

        Assert.DoesNotContain("<user-secrets", string.Join(' ', result.Failures!), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Placeholder)]
    public void TheDocsClientId_IsRequiredInDevelopment(string? docs)
    {
        var result = Validate(new EntraOptions { TenantId = Tenant, ApiClientId = Api, DocsClientId = docs }, "Development");

        var failure = Assert.Single(result.Failures!);
        Assert.Contains("Entra:DocsClientId must be a GUID", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    public void TheDocsClientId_IsOptionalOutsideDevelopment(string environment)
    {
        Assert.True(Validate(new EntraOptions { TenantId = Tenant, ApiClientId = Api, DocsClientId = null }, environment).Succeeded);
        Assert.True(Validate(new EntraOptions { TenantId = Tenant, ApiClientId = Api, DocsClientId = "" }, environment).Succeeded);
    }

    [Fact]
    public void ADocsClientIdThatIsSet_MustBeAGuid_InAnyEnvironment()
    {
        var result = Validate(new EntraOptions { TenantId = Tenant, ApiClientId = Api, DocsClientId = Placeholder }, "Production");

        Assert.Contains("Entra:DocsClientId must be a GUID", Assert.Single(result.Failures!), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryProblem_IsReportedAtOnce()
    {
        var result = Validate(new EntraOptions { Instance = "http://insecure.example.test/", TenantId = null, ApiClientId = null, DocsClientId = null }, "Development");

        Assert.Equal(4, result.Failures!.Count());
    }

    [Theory]
    [InlineData("http://login.microsoftonline.com/")]
    [InlineData("login.microsoftonline.com")]
    [InlineData("")]
    public void TheInstance_MustBeAnAbsoluteHttpsUrl(string instance)
    {
        var result = Validate(new EntraOptions { Instance = instance, TenantId = Tenant, ApiClientId = Api, DocsClientId = Docs });

        Assert.Contains("Entra:Instance", Assert.Single(result.Failures!), StringComparison.Ordinal);
    }

    [Fact]
    public void TheDerivedUrls_FollowTheTenantAndTheApi()
    {
        var options = Valid();

        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/v2.0", options.Authority);
        Assert.Equal(options.Authority, options.Issuer);
        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/v2.0/.well-known/openid-configuration", options.MetadataAddress);
        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize", options.AuthorizationUrl);
        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token", options.TokenUrl);
        Assert.Equal($"api://{Api}/Alerts.Access", options.ApiScope);
    }

    [Fact]
    public void ATrailingSlashOnTheInstance_DoesNotDoubleUpInTheUrls()
    {
        var withSlash = new EntraOptions { Instance = "https://login.microsoftonline.com/", TenantId = Tenant };
        var without = new EntraOptions { Instance = "https://login.microsoftonline.com", TenantId = Tenant };

        Assert.Equal(withSlash.Authority, without.Authority);
    }
}
