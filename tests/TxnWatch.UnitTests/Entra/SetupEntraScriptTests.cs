using System.Text.Json.Nodes;
using TxnWatch.UnitTests.Scripts;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// scripts/Setup-Entra.ps1, run for real (in Windows PowerShell 5.1 and, where installed, PowerShell 7) against a fake
/// az that answers from recorded Graph objects with fake IDs. Nothing reaches Entra: writes are recorded, not applied.
/// <para>
/// Regression for the first real -Check (2026-12-07, Windows PowerShell 5.1): a correct setup was reported as a missing
/// identifier URI, missing scope and roles, extras named <c>''</c>, three redirect URIs and two credentials that
/// weren't there, and "Microsoft Graph has no delegated permission 'openid'". The cause: one-item lists nested inside
/// another list, empty lists counted as one item.
/// </para>
/// </summary>
[Trait("Category", "Scripts")]
[Collection(ScriptProcessTests.Name)]
public class SetupEntraScriptTests
{
    private const string ApiPath = "/applications/" + FakeTenant.ApiObjectId;
    private const string DocsPath = "/applications/" + FakeTenant.DocsObjectId;
    private const string ApiSpPath = "/servicePrincipals/" + FakeTenant.ApiSpId;

    public static TheoryData<string> Hosts() => SetupEntraRuns.Hosts();

    private static async Task<ScriptRun> Run(string host, string scenario, string mode)
    {
        var run = await SetupEntraRuns.Get(host, scenario, mode);
        Assert.True(run.Threw is null, run.Transcript);
        return run;
    }

    private static void AssertResult(ScriptRun run, string status, string message) =>
        Assert.True(run.Results.Contains((status, message)), $"expected '{status} {message}' in:{Environment.NewLine}{run.Transcript}");

    private static void AssertResultStartsWith(ScriptRun run, string status, string start) =>
        Assert.True(
            run.Results.Any(r => r.Status == status && r.Message.StartsWith(start, StringComparison.Ordinal)),
            $"expected '{status} {start}…' in:{Environment.NewLine}{run.Transcript}");

    private static void AssertWrite(ScriptRun run, string method, string path, string expectedBody)
    {
        var expected = JsonNode.Parse(expectedBody);
        Assert.True(
            run.Writes.Any(w => w.Method == method && w.Path == path && w.Body is not null && JsonNode.DeepEquals(JsonNode.Parse(w.Body), expected)),
            $"expected {method} {path} {expectedBody}; the writes were:{Environment.NewLine}" +
            string.Join(Environment.NewLine, run.Writes.Select(w => $"{w.Method} {w.Path} {w.Body}")));
    }

    // ---------------------------------------------------------------------------------------------- a correct setup

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ACorrectSetup_ChecksClean(string host)
    {
        var run = await Run(host, "matching", "Check");

        Assert.True(run.Problems.Count == 0, run.Transcript);
        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Writes);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task OneItemLists_AreReadAsOneItem(string host)
    {
        // Identifier URIs, the API's scope and the docs app's SPA redirect URI are one-item lists.
        var run = await Run(host, "matching", "Check");

        AssertResult(run, "OK", "identifier URI api://" + FakeTenant.ApiAppId);
        AssertResult(run, "OK", "scope 'Alerts.Access' matches");
        AssertResult(run, "OK", "SPA redirect URI https://localhost:7243/scalar/v1");
        Assert.DoesNotContain(run.Lines, l => l.Contains("''", StringComparison.Ordinal));
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ManyItemLists_AreReadItemByItem(string host)
    {
        var run = await Run(host, "matching", "Check");

        AssertResult(run, "OK", "role 'Alerts.Reader' matches");
        AssertResult(run, "OK", "role 'Alerts.Reviewer' matches");
        AssertResult(run, "OK", "'TxnWatch API Docs' requests exactly: Alerts.Access, openid, profile");
        AssertResult(run, "OK", "admin consent for 'openid profile' on Microsoft Graph");
        AssertResult(run, "OK", "'txnwatch-reader@contoso.onmicrosoft.com' has role 'Alerts.Reader'");
        AssertResult(run, "OK", "'txnwatch-reviewer@contoso.onmicrosoft.com' has role 'Alerts.Reviewer'");
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task EmptyLists_CountZero(string host)
    {
        var run = await Run(host, "matching", "Check");

        AssertResult(run, "OK", "API app has no redirect URIs");
        AssertResult(run, "OK", "API app has no secrets or certificates");
        AssertResult(run, "OK", "no API permissions requested (the API calls nothing)");
        AssertResult(run, "OK", "'TxnWatch API Docs' has no secrets or certificates");
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task TheClientIds_ArePrinted(string host)
    {
        var run = await Run(host, "matching", "Check");

        Assert.Contains("Tenant ID:        " + FakeTenant.TenantId, run.Lines);
        Assert.Contains("API client ID:    " + FakeTenant.ApiAppId, run.Lines);
        Assert.Contains("Docs client ID:   " + FakeTenant.DocsAppId, run.Lines);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ACorrectSetup_InCreateMode_WritesNothing(string host)
    {
        var run = await Run(host, "matching", "Create");

        Assert.True(run.Writes.Count == 0, string.Join(Environment.NewLine, run.Writes));
        Assert.Equal(0, run.ExitCode);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ACorrectSetup_WithForce_WritesNothing(string host)
    {
        // The old script, reading every scope and role as '', would have "removed" them all here.
        var run = await Run(host, "matching", "Force");

        Assert.True(run.Writes.Count == 0, string.Join(Environment.NewLine, run.Writes));
        Assert.Equal(0, run.ExitCode);
    }

    // ---------------------------------------------------------------------------------------------- drift

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task Drift_IsReported_AndCheckWritesNothing(string host)
    {
        var run = await Run(host, "drifted", "Check");

        AssertResult(run, "DIFFERS", "access token version is 1, expected 2 (guide step 5)");
        AssertResult(run, "DIFFERS", "role 'Alerts.Reviewer' differs in description; run with -Force to fix it");
        AssertResult(run, "EXTRA", "scope 'Alerts.Admin' is not in the manifest; run with -Force to remove it");
        AssertResultStartsWith(run, "EXTRA", "the API app requests API permissions");
        AssertResultStartsWith(run, "FAIL", "'TxnWatch API': assignment required is OFF");
        AssertResultStartsWith(run, "EXTRA", "1 redirect URI(s) on the 'web' platform");
        AssertResultStartsWith(run, "FAIL", "'TxnWatch API Docs': implicit grant is ON");
        AssertResultStartsWith(run, "FAIL", "'TxnWatch API Docs' has 1 secret(s) and 0 certificate(s)");
        AssertResult(run, "EXTRA", "admin consent on Microsoft Graph also grants: User.Read; run with -Force to remove it");
        AssertResult(run, "EXTRA", "'Tenant Admin' is also assigned to the API; run with -Force to remove it");
        AssertResult(run, "OK", "scope 'Alerts.Access' matches");
        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Writes);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task Force_FixesWhatItRead_WithWellFormedBodies(string host)
    {
        var run = await Run(host, "drifted", "Force");

        const string access = """
            { "id": "f0000000-0000-4000-8000-000000000111", "isEnabled": true, "value": "Alerts.Access", "type": "Admin",
              "adminConsentDisplayName": "Access TxnWatch alerts",
              "adminConsentDescription": "Lets the signed-in user call the TxnWatch alerts API. What they may do there depends on their app role.",
              "userConsentDisplayName": null, "userConsentDescription": null }
            """;
        const string admin = """
            { "id": "f0000000-0000-4000-8000-000000000112", "isEnabled": false, "value": "Alerts.Admin", "type": "Admin",
              "adminConsentDisplayName": "Administer alerts", "adminConsentDescription": "Administer alerts",
              "userConsentDisplayName": null, "userConsentDescription": null }
            """;
        const string reader = """
            { "id": "f0000000-0000-4000-8000-000000000121", "isEnabled": true, "value": "Alerts.Reader", "displayName": "Alerts reader",
              "description": "List and view AML alerts", "allowedMemberTypes": [ "User" ] }
            """;

        AssertWrite(run, "PATCH", ApiPath, """{ "api": { "requestedAccessTokenVersion": 2 } }""");
        // A scope not in the manifest: disabled and saved, then removed.
        AssertWrite(run, "PATCH", ApiPath, $$"""{ "api": { "oauth2PermissionScopes": [ {{access}}, {{admin}} ] } }""");
        AssertWrite(run, "PATCH", ApiPath, $$"""{ "api": { "oauth2PermissionScopes": [ {{access}} ] } }""");
        // A role that differs: disabled as it is, then changed to the manifest's text.
        AssertWrite(run, "PATCH", ApiPath, $$"""
            { "appRoles": [ {{reader}},
              { "id": "f0000000-0000-4000-8000-000000000122", "isEnabled": false, "value": "Alerts.Reviewer", "displayName": "Alerts reviewer",
                "description": "List and close alerts", "allowedMemberTypes": [ "User" ] } ] }
            """);
        AssertWrite(run, "PATCH", ApiPath, $$"""
            { "appRoles": [ {{reader}},
              { "id": "f0000000-0000-4000-8000-000000000122", "isEnabled": true, "value": "Alerts.Reviewer", "displayName": "Alerts reviewer",
                "description": "List, view and close AML alerts", "allowedMemberTypes": [ "User" ] } ] }
            """);
        AssertWrite(run, "PATCH", ApiPath, """{ "requiredResourceAccess": [] }""");
        AssertWrite(run, "PATCH", ApiSpPath, """{ "appRoleAssignmentRequired": true }""");
        AssertWrite(run, "PATCH", DocsPath, """{ "web": { "redirectUris": [] } }""");
        AssertWrite(run, "PATCH", DocsPath, """{ "web": { "implicitGrantSettings": { "enableAccessTokenIssuance": false, "enableIdTokenIssuance": false } } }""");
        AssertWrite(run, "PATCH", "/oauth2PermissionGrants/fake-grant-docs-to-graph", """{ "scope": "openid profile" }""");
        Assert.Contains(run.Writes, w => w is { Method: "DELETE", Path: ApiSpPath + "/appRoleAssignedTo/fake-assignment-admin" });
        Assert.Equal(11, run.Writes.Count);

        // The secret is never removed by the script: still FAIL, so still exit 1.
        AssertResultStartsWith(run, "FAIL", "'TxnWatch API Docs' has 1 secret(s)");
        Assert.Equal(1, run.ExitCode);
    }

    // ---------------------------------------------------------------------------------------------- answers it can't read

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task Force_NeverActsOnAnAnswerItCouldNotRead(string host)
    {
        // The old script read every role as a role named '': with -Force it would have "removed" them.
        var run = await Run(host, "unreadable-role", "Force");

        AssertResultStartsWith(run, "FAIL", "app registration 'TxnWatch API': could not read Graph's answer (app registration 'TxnWatch API', an app role: 'value' is missing");
        Assert.True(run.Writes.Count == 0, string.Join(Environment.NewLine, run.Writes));
        Assert.DoesNotContain(run.Lines, l => l.Contains("''", StringComparison.Ordinal));
        Assert.Equal(1, run.ExitCode);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task Force_StopsWriting_AfterTheFirstAnswerItCouldNotRead(string host)
    {
        var run = await Run(host, "unreadable-later", "Force");

        // Before: read fine, fixed.
        AssertWrite(run, "PATCH", ApiSpPath, """{ "appRoleAssignmentRequired": true }""");
        // The docs app's answer has no 'spa': FAIL, and the rest of the run is read-only.
        AssertResultStartsWith(run, "FAIL", "app registration 'TxnWatch API Docs': could not read Graph's answer");
        // After: the extra assignment is reported, not removed.
        AssertResultStartsWith(run, "EXTRA", "'Tenant Admin' is also assigned to the API");
        Assert.Single(run.Writes);
        Assert.Equal(1, run.ExitCode);
    }

    // ---------------------------------------------------------------------------------------------- before setup, and preflight

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task AnEmptyTenant_ReportsEverythingMissing(string host)
    {
        var run = await Run(host, "empty", "Check");

        AssertResult(run, "MISSING", "app registration 'TxnWatch API' (guide steps 2 to 6)");
        AssertResult(run, "MISSING", "app registration 'TxnWatch API Docs' (guide steps 8 and 9)");
        AssertResultStartsWith(run, "MISSING", "user 'txnwatch-reader@contoso.onmicrosoft.com' not found");
        AssertResultStartsWith(run, "MISSING", "user 'txnwatch-reviewer@contoso.onmicrosoft.com' not found");
        Assert.DoesNotContain(run.Results, r => r.Status is "FAIL" or "EXTRA");
        Assert.Contains(run.Lines, l => l.TrimEnd() == "Docs client ID:");
        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Writes);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task NotSignedIn_StopsAtPreflight(string host)
    {
        var run = await Run(host, "not-signed-in", "Check");

        Assert.Contains(run.Lines, l => l.StartsWith("PREFLIGHT FAILED: not logged in to the Azure CLI", StringComparison.Ordinal));
        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Writes);
    }
}
