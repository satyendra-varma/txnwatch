namespace TxnWatch.Api.Security;

/// <summary>
/// The names the API checks in a token. They must equal <c>scripts/entra/txnwatch-entra.json</c>, the single source of
/// truth that the setup script reads and the portal guide quotes; a unit test checks all three.
/// </summary>
public static class Entra
{
    /// <summary>The API's one delegated scope: "this client may call TxnWatch on behalf of the signed-in user".</summary>
    public const string Scope = "Alerts.Access";

    /// <summary>The OpenAPI security scheme's name (the docs page's Authorize button).</summary>
    public const string SecuritySchemeName = "Entra";

    /// <summary>App roles: what the signed-in user may do. Entra writes the assigned ones into the <c>roles</c> claim.</summary>
    public static class Roles
    {
        public const string Reader = "Alerts.Reader";

        public const string Reviewer = "Alerts.Reviewer";
    }

    /// <summary>
    /// v2 access-token claim names, read as they are in the token (<c>MapInboundClaims = false</c>): no mapping to the
    /// long WS-* URIs (<c>http://schemas.microsoft.com/identity/claims/objectidentifier</c> and so on).
    /// </summary>
    public static class Claims
    {
        /// <summary>Delegated scopes, space-separated in one string. Absent from app-only tokens.</summary>
        public const string Scope = "scp";

        /// <summary>App roles assigned to the user (or, in an app-only token, to the calling app).</summary>
        public const string Roles = "roles";

        /// <summary>The user's object id in the tenant: stable and unique, the audit key. Never a name or an email.</summary>
        public const string ObjectId = "oid";

        public const string TenantId = "tid";

        /// <summary>The display name. Present only when the client asked for the <c>profile</c> scope.</summary>
        public const string Name = "name";
    }

    public static class Policies
    {
        /// <summary>Authenticated, scope <see cref="Scope"/>, and role Reader or Reviewer.</summary>
        public const string ReadAlerts = "ReadAlerts";

        /// <summary>Authenticated, scope <see cref="Scope"/>, and role Reviewer.</summary>
        public const string ReviewAlerts = "ReviewAlerts";
    }
}
