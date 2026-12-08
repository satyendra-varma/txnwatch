using System.Text.Json.Nodes;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// Tenants for <see cref="SetupEntraScriptTests"/>: <c>fixtures/graph-matching.json</c> (a correct setup, fake IDs) and
/// variations of it, each changed on purpose in the places its name says. <see cref="Answers"/> turns a tenant into the
/// answers the fake az gives: what Graph would return for each GET the script can make.
/// </summary>
internal static class FakeTenant
{
    public const string TenantId = "f0000000-0000-4000-8000-000000000001";
    public const string ApiObjectId = "f0000000-0000-4000-8000-000000000101";
    public const string ApiAppId = "f0000000-0000-4000-8000-000000000102";
    public const string ApiSpId = "f0000000-0000-4000-8000-000000000103";
    public const string DocsObjectId = "f0000000-0000-4000-8000-000000000201";
    public const string DocsAppId = "f0000000-0000-4000-8000-000000000202";
    public const string AdminUserId = "f0000000-0000-4000-8000-000000000403";
    public const string ReaderRoleId = "f0000000-0000-4000-8000-000000000121";
    public const string GraphAppId = "00000003-0000-0000-c000-000000000000";

    public const string ApiName = "TxnWatch API";
    public const string DocsName = "TxnWatch API Docs";

    // What the script filters each collection by.
    private static readonly (string Collection, string[] FilterBy)[] Filterable =
    [
        ("applications", ["displayName", "appId"]),
        ("servicePrincipals", ["appId", "displayName"]),
        ("oauth2PermissionGrants", ["clientId"]),
        ("users", ["userPrincipalName"]),
    ];

    public static JsonObject Scenario(string name) => name switch
    {
        "matching" => Matching(),
        "drifted" => Drifted(),
        "unreadable-role" => UnreadableRole(),
        "unreadable-later" => UnreadableLater(),
        "empty" => Empty(),
        "not-signed-in" => NotSignedIn(),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such fake tenant"),
    };

    public static JsonObject Matching() =>
        JsonNode.Parse(EntraManifest.ReadRepoFile("tests", "TxnWatch.UnitTests", "Entra", "fixtures", "graph-matching.json"))!.AsObject();

    /// <summary>Hand-made mistakes the script must report, and with -Force fix (all but the secret).</summary>
    public static JsonObject Drifted()
    {
        var t = Matching();
        var api = App(t, ApiName);
        api["api"]!["requestedAccessTokenVersion"] = null;
        api["requiredResourceAccess"] = JsonNode.Parse(
            $$"""[ { "resourceAppId": "{{GraphAppId}}", "resourceAccess": [ { "id": "f0000000-0000-4000-8000-000000000313", "type": "Scope" } ] } ]""");
        api["appRoles"]![1]!["description"] = "List and close alerts";
        api["api"]!["oauth2PermissionScopes"]!.AsArray().Add(JsonNode.Parse(
            """
            { "adminConsentDescription": "Administer alerts", "adminConsentDisplayName": "Administer alerts",
              "id": "f0000000-0000-4000-8000-000000000112", "isEnabled": true, "type": "Admin",
              "userConsentDescription": null, "userConsentDisplayName": null, "value": "Alerts.Admin" }
            """));
        Sp(t, ApiName)["appRoleAssignmentRequired"] = false;

        var docs = App(t, DocsName);
        docs["web"]!["redirectUris"] = new JsonArray("https://localhost:7243/signin-oidc");
        docs["web"]!["implicitGrantSettings"]!["enableIdTokenIssuance"] = true;
        docs["passwordCredentials"] = JsonNode.Parse(
            """
            [ { "customKeyIdentifier": null, "displayName": "dev", "endDateTime": "2027-06-07T00:00:00Z", "hint": "Abc",
                "keyId": "f0000000-0000-4000-8000-000000000291", "secretText": null, "startDateTime": "2026-12-07T00:00:00Z" } ]
            """);

        Grant(t, "fake-grant-docs-to-graph")["scope"] = "openid profile User.Read";
        AssignAdminAsReader(t);
        return t;
    }

    /// <summary>One of the API's roles has no 'value' in Graph's answer (the old script read every role that way).</summary>
    public static JsonObject UnreadableRole()
    {
        var t = Matching();
        App(t, ApiName)["appRoles"]![1]!.AsObject().Remove("value");
        return t;
    }

    /// <summary>
    /// Drift the script reads fine and fixes (assignment required off), then a docs app whose answer has no 'spa', then
    /// drift after it (an extra role assignment) that -Force must leave alone: the run is read-only by then.
    /// </summary>
    public static JsonObject UnreadableLater()
    {
        var t = Matching();
        Sp(t, ApiName)["appRoleAssignmentRequired"] = false;
        App(t, DocsName).Remove("spa");
        AssignAdminAsReader(t);
        return t;
    }

    /// <summary>A tenant before the guide: no TxnWatch objects, no test users.</summary>
    public static JsonObject Empty()
    {
        var t = Matching();
        t["applications"] = new JsonArray();
        var graphOnly = t["servicePrincipals"]!.AsArray().Where(sp => (string?)sp!["appId"] == GraphAppId).Select(sp => sp!.DeepClone()).ToArray();
        t["servicePrincipals"] = new JsonArray(graphOnly);
        t["oauth2PermissionGrants"] = new JsonArray();
        var adminOnly = t["users"]!.AsArray().Where(u => (string?)u!["id"] == AdminUserId).Select(u => u!.DeepClone()).ToArray();
        t["users"] = new JsonArray(adminOnly);
        t["appRoleAssignedTo"] = new JsonObject();
        return t;
    }

    public static JsonObject NotSignedIn()
    {
        var t = Matching();
        t["account"] = null;
        return t;
    }

    /// <summary>
    /// The fake az's answers: <c>{ "account": "&lt;json&gt;", "get": { "&lt;decoded path&gt;": "&lt;json&gt;" } }</c>. The JSON is
    /// kept as text, so the PowerShell side passes Graph's answers to the script exactly as written here.
    /// </summary>
    public static string Answers(JsonObject tenant)
    {
        var get = new JsonObject();

        void Page(string key, IEnumerable<JsonNode?> items, string context) =>
            get[key] = new JsonObject
            {
                ["@odata.context"] = "https://graph.microsoft.com/v1.0/$metadata#" + context,
                ["value"] = new JsonArray(items.Select(i => i?.DeepClone()).ToArray()),
            }.ToJsonString();

        foreach (var (collection, filterBy) in Filterable)
        {
            var items = tenant[collection]!.AsArray();
            foreach (var item in items)
            {
                get["/" + collection + "/" + (string)item!["id"]!] = item.ToJsonString();
            }

            foreach (var property in filterBy)
            {
                foreach (var group in items.Where(i => i![property] is JsonValue).GroupBy(i => (string)i![property]!, StringComparer.Ordinal))
                {
                    Page($"/{collection}?$filter={property} eq '{group.Key.Replace("'", "''", StringComparison.Ordinal)}'", group, collection);
                }
            }
        }

        Page("/organization", tenant["organization"]!.AsArray(), "organization");
        foreach (var sp in tenant["servicePrincipals"]!.AsArray())
        {
            var id = (string)sp!["id"]!;
            Page($"/servicePrincipals/{id}/appRoleAssignedTo", tenant["appRoleAssignedTo"]?[id]?.AsArray() ?? [], "appRoleAssignments");
        }

        return new JsonObject { ["account"] = tenant["account"]?.ToJsonString(), ["get"] = get }.ToJsonString();
    }

    private static JsonObject App(JsonObject tenant, string displayName) =>
        tenant["applications"]!.AsArray().Single(a => (string?)a!["displayName"] == displayName)!.AsObject();

    private static JsonObject Sp(JsonObject tenant, string displayName) =>
        tenant["servicePrincipals"]!.AsArray().Single(s => (string?)s!["displayName"] == displayName)!.AsObject();

    private static JsonObject Grant(JsonObject tenant, string id) =>
        tenant["oauth2PermissionGrants"]!.AsArray().Single(g => (string?)g!["id"] == id)!.AsObject();

    private static void AssignAdminAsReader(JsonObject tenant) =>
        tenant["appRoleAssignedTo"]![ApiSpId]!.AsArray().Add(JsonNode.Parse(
            $$"""
            { "id": "fake-assignment-admin", "appRoleId": "{{ReaderRoleId}}", "createdDateTime": "2026-12-07T19:00:00Z",
              "deletedDateTime": null, "principalDisplayName": "Tenant Admin", "principalId": "{{AdminUserId}}",
              "principalType": "User", "resourceDisplayName": "{{ApiName}}", "resourceId": "{{ApiSpId}}" }
            """));
}
