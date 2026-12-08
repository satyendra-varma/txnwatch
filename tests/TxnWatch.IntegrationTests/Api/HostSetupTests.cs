using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// Gates G9 and G10. This test project references both the API and the Monitor, and both ship appsettings*.json: each host
/// must read its own, from its own content root, and the API's test host must never talk to Splunk.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HostSetupTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    [Fact]
    public void TheApiHost_UsesTheApisContentRoot_NotTheMonitorsOrTheTestProjects()
    {
        var environment = Factory.Services.GetRequiredService<IWebHostEnvironment>();

        Assert.Equal("TxnWatch.Api", new DirectoryInfo(environment.ContentRootPath).Name);
        Assert.Equal("src", new DirectoryInfo(environment.ContentRootPath).Parent!.Name);
        Assert.True(File.Exists(Path.Combine(environment.ContentRootPath, "appsettings.json")));
        Assert.Equal("TxnWatch.Api", environment.ApplicationName);
        Assert.Equal("Testing", environment.EnvironmentName);
    }

    [Fact]
    public void TheApiHost_ReadsTheApisAppsettings_AndNotTheMonitors()
    {
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();

        Assert.Equal("100", configuration["Alerts:MaxPageSize"]); // the API's appsettings.json
        Assert.Equal("https://login.microsoftonline.com/", configuration["Entra:Instance"]);
        Assert.Null(configuration["Monitor:ConsumerGroup"]);
        Assert.False(configuration.GetSection("Monitor").Exists(), "The Monitor's appsettings.json leaked into the API host.");
    }

    [Fact]
    public void TheApiHost_DoesNotReadAppsettingsDevelopment_InTesting()
    {
        // Development's file holds the developer database, Splunk's address and its CA path: none of it applies here.
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();

        Assert.NotEqual("Development", Factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
        Assert.DoesNotContain("5435", configuration["ConnectionStrings:TxnWatch"], StringComparison.Ordinal);
        Assert.Equal(Db.ConnectionString, configuration["ConnectionStrings:TxnWatch"]);
    }

    [Fact]
    public void TheApiHost_SendsNothingToSplunk()
    {
        // G10, asserted in ApiFactory and again here with the reason: no URL at all.
        var splunk = Factory.Services.GetRequiredService<TxnWatch.Observability.SplunkSinkSettings>();

        Assert.False(splunk.IsOn);
        Assert.False(splunk.IsMisconfigured);
        Assert.Contains("no Splunk:Url", splunk.OffReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADevelopmentHost_StillSendsNothingToSplunk_WhateverThisMachinesSecretsHold()
    {
        // Development reads appsettings.Development.json (Splunk's URL) and the user-secrets (its token): on a machine with
        // both, the sink would be on. The test host blanks the URL, so it is off, and no test ever reaches a running Splunk.
        var database = await NewDatabaseAsync(migrate: true);
        await using var factory = new ApiFactory(database.ConnectionString, "Development");

        var splunk = factory.Services.GetRequiredService<TxnWatch.Observability.SplunkSinkSettings>();

        Assert.False(splunk.IsOn);
        Assert.Equal("Development", factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
    }

    [Fact]
    public async Task TheApi_NeverAppliesMigrations_ItStartsAgainstWhateverSchemaIsThere()
    {
        // The Monitor owns the schema. A host started on an empty database leaves it empty.
        var empty = await NewDatabaseAsync(migrate: false);
        await using var factory = new ApiFactory(empty.ConnectionString);
        using var client = factory.CreateClient();
        await GetAsync(client, "/health/ready");
        await GetAsync(client, "/alerts", FakeToken.Reader().Build());

        await using var db = empty.NewContext();
        Assert.Empty(await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions
            .GetAppliedMigrationsAsync(db.Database, TestContext.Current.CancellationToken));
    }
}
