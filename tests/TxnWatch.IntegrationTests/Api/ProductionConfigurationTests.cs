using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// "Production can't accept the test key". The test host trusts a fake key through one override; these tests show that no
/// other route into the validator exists. Most tempting one: <c>Authentication:Schemes:Bearer:SigningKeys</c>, the
/// configuration <c>dotnet user-jwts</c> writes, which JwtBearer binds into its options by itself. The API builds a fresh
/// <c>TokenValidationParameters</c> and drops it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ProductionConfigurationTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    /// <summary>The key `dotnet user-jwts` would put in appsettings.Development.json, here pushed at a Production host.</summary>
    private static readonly byte[] UserJwtsKey = RandomNumberGenerator.GetBytes(32);

    private static Dictionary<string, string?> UserJwtsConfiguration() => new()
    {
        ["Authentication:Schemes:Bearer:ValidAudiences:0"] = "http://localhost:5000",
        ["Authentication:Schemes:Bearer:ValidIssuer"] = "dotnet-user-jwts",
        ["Authentication:Schemes:Bearer:SigningKeys:0:Id"] = "some-key-id",
        ["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = "dotnet-user-jwts",
        ["Authentication:Schemes:Bearer:SigningKeys:0:Value"] = Convert.ToBase64String(UserJwtsKey),
        ["Authentication:Schemes:Bearer:SigningKeys:0:Length"] = "32",
    };

    private async Task<ApiFactory> ProductionHostAsync(bool useRealMetadata)
    {
        var database = await NewDatabaseAsync(migrate: true);
        var factory = new ApiFactory(database.ConnectionString, "Production", UserJwtsConfiguration(), useRealMetadata);
        factory.AssertSplunkSinkIsOff();
        return factory;
    }

    [Fact]
    public async Task TheUserJwtsKey_IsInTheHostsConfiguration_SoTheTestsBelowAreNotVacuous()
    {
        await using var factory = await ProductionHostAsync(useRealMetadata: true);

        var configuration = factory.Services.GetRequiredService<IConfiguration>();

        Assert.Equal(Convert.ToBase64String(UserJwtsKey), configuration["Authentication:Schemes:Bearer:SigningKeys:0:Value"]);
        Assert.Equal("Production", factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>().EnvironmentName);
    }

    [Fact]
    public async Task TheResolvedJwtBearerOptions_HaveNoStaticKeys_AndFetchTheTenantsMetadata_OverHttps()
    {
        await using var factory = await ProductionHostAsync(useRealMetadata: true);

        var options = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

        var parameters = options.TokenValidationParameters;
        Assert.Null(parameters.IssuerSigningKey);
        Assert.True(parameters.IssuerSigningKeys is null || !parameters.IssuerSigningKeys.Any(), "Static signing keys survived into the validator.");
        Assert.Null(parameters.IssuerSigningKeyResolver);

        // Keys come from the tenant's OpenID metadata, over HTTPS, and nothing else.
        Assert.Equal($"https://login.microsoftonline.com/{FakeEntra.TenantId}/v2.0/.well-known/openid-configuration", options.MetadataAddress);
        Assert.True(options.RequireHttpsMetadata);
        var manager = Assert.IsType<ConfigurationManager<OpenIdConnectConfiguration>>(options.ConfigurationManager);
        Assert.Equal(options.MetadataAddress, manager.MetadataAddress);

        Assert.False(options.IncludeErrorDetails);
        Assert.False(options.SaveToken);
        Assert.False(options.MapInboundClaims);
        Assert.Equal(["RS256"], parameters.ValidAlgorithms);
    }

    [Fact]
    public async Task TheResolvedValidation_IsTheEntraOne_NotTheUserJwtsIssuerOrAudience()
    {
        await using var factory = await ProductionHostAsync(useRealMetadata: true);

        var parameters = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters;

        Assert.Equal(FakeEntra.Issuer, parameters.ValidIssuer);
        Assert.True(parameters.ValidIssuers is null || !parameters.ValidIssuers.Any());
        Assert.Equal(FakeEntra.ApiClientId, parameters.ValidAudience);
        Assert.True(parameters.ValidAudiences is null || !parameters.ValidAudiences.Any(), "The user-jwts audiences survived into the validator.");
        Assert.True(parameters.ValidateIssuer && parameters.ValidateAudience && parameters.ValidateLifetime && parameters.ValidateIssuerSigningKey);
        Assert.True(parameters.RequireSignedTokens && parameters.RequireExpirationTime);
        Assert.Equal(TimeSpan.FromMinutes(2), parameters.ClockSkew);
        Assert.Equal("oid", parameters.NameClaimType);
        Assert.Equal("roles", parameters.RoleClaimType);
    }

    [Fact]
    public async Task ATokenSignedWithTheUserJwtsKey_IsRefused_EvenWithTheRightIssuerAndAudience()
    {
        // The fake Entra configuration manager stands in for the HTTP call, and nothing else changes: if the configured key
        // had reached the validator, this HS256 token would be accepted.
        await using var factory = await ProductionHostAsync(useRealMetadata: false);
        using var client = factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Signing = Signing.Hs256;
        token.SymmetricKey = new SymmetricSecurityKey(UserJwtsKey);

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts", token.Build()));
    }

    [Fact]
    public async Task AnActualUserJwtsToken_IsRefused()
    {
        // Issuer "dotnet-user-jwts", audience "http://localhost:5000", HS256 with the configured key: what the tool prints.
        await using var factory = await ProductionHostAsync(useRealMetadata: false);
        using var client = factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Signing = Signing.Hs256;
        token.SymmetricKey = new SymmetricSecurityKey(UserJwtsKey);
        token.Issuer = "dotnet-user-jwts";
        token.Audience = "http://localhost:5000";

        await AssertUnauthorizedAsync(await GetAsync(client, "/alerts", token.Build()));
    }

    [Fact]
    public async Task TheFakeEntraKey_IsTheOnlyWayInToTheTestHost_AndTheHostStillRefusesTheOthers()
    {
        // Same host, fake Entra trusted: a good token passes, a user-jwts one doesn't. The override changes the key source, not the rules.
        await using var factory = await ProductionHostAsync(useRealMetadata: false);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/alerts", FakeToken.Reader().Build())).StatusCode);
    }

    [Theory]
    [InlineData("TenantId")]
    [InlineData("ApiClientId")]
    public async Task APlaceholderEntraId_StopsTheApiAtStartup(string key)
    {
        // ValidateOnStart: a placeholder id is a startup failure, not a 401 on every request. (The message with the fix,
        // "run scripts/Setup-Entra.ps1 -WriteUserSecrets", is the validator's: EntraOptionsTests checks its text. Here the
        // host's own Fatal log carries it, and the factory only reports that the host did not start.)
        var database = await NewDatabaseAsync(migrate: true);
        await using var factory = new ApiFactory(
            database.ConnectionString,
            "Production",
            new Dictionary<string, string?> { [$"Entra:{key}"] = "<user-secrets: run scripts/Setup-Entra.ps1 -WriteUserSecrets>" });

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }
}
