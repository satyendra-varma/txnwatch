using Microsoft.Extensions.Options;

namespace TxnWatch.Api.Security;

/// <summary>
/// Section <c>Entra</c>. The IDs aren't secrets, but they stay out of the public repo: user-secrets in Development
/// (<c>scripts/Setup-Entra.ps1 -WriteUserSecrets</c>), <c>Entra__TenantId</c> and friends elsewhere. appsettings.json holds
/// placeholders, which fail validation at startup with the fix in the message.
/// </summary>
public sealed class EntraOptions
{
    public const string SectionName = "Entra";

    /// <summary>The Entra endpoint for the public cloud. Sovereign clouds have their own.</summary>
    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>The directory (tenant) id: single tenant, so tokens from any other directory fail the issuer check.</summary>
    public string? TenantId { get; set; }

    /// <summary>The "TxnWatch API" app registration's client id: the <c>aud</c> of every token the API accepts.</summary>
    public string? ApiClientId { get; set; }

    /// <summary>The "TxnWatch API Docs" app registration's client id: the docs page signs in as this public client.</summary>
    public string? DocsClientId { get; set; }

    private string InstanceRoot => Instance.TrimEnd('/');

    /// <summary><c>{Instance}{tenant}/v2.0</c>: where the OpenID metadata (and with it the signing keys) comes from.</summary>
    public string Authority => $"{InstanceRoot}/{TenantId}/v2.0";

    /// <summary>A v2 token's <c>iss</c>: the same URL as the authority.</summary>
    public string Issuer => Authority;

    public string MetadataAddress => $"{Authority}/.well-known/openid-configuration";

    public string AuthorizationUrl => $"{InstanceRoot}/{TenantId}/oauth2/v2.0/authorize";

    public string TokenUrl => $"{InstanceRoot}/{TenantId}/oauth2/v2.0/token";

    /// <summary>The full scope a client asks for: <c>api://{ApiClientId}/Alerts.Access</c>.</summary>
    public string ApiScope => $"api://{ApiClientId}/{Entra.Scope}";
}

/// <summary>
/// Runs at startup (ValidateOnStart): a missing or placeholder id stops the API with the fix in the message, instead of
/// a 401 on every request.
/// </summary>
public sealed class EntraOptionsValidator(IHostEnvironment environment) : IValidateOptions<EntraOptions>
{
    public ValidateOptionsResult Validate(string? name, EntraOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (!Uri.TryCreate(options.Instance, UriKind.Absolute, out var instance) || instance.Scheme != Uri.UriSchemeHttps)
        {
            failures.Add("Entra:Instance must be an absolute https URL, e.g. https://login.microsoftonline.com/.");
        }

        RequireGuid(failures, nameof(EntraOptions.TenantId), options.TenantId);
        RequireGuid(failures, nameof(EntraOptions.ApiClientId), options.ApiClientId);

        // The docs page exists only in Development; elsewhere the id is optional, but if it's set it must be a GUID.
        if (environment.IsDevelopment() || !string.IsNullOrWhiteSpace(options.DocsClientId))
        {
            RequireGuid(failures, nameof(EntraOptions.DocsClientId), options.DocsClientId);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void RequireGuid(List<string> failures, string key, string? value)
    {
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
        {
            // The value isn't echoed: a placeholder says nothing useful, and a pasted token would be worse.
            failures.Add(
                $"Entra:{key} must be a GUID. In Development run scripts/Setup-Entra.ps1 -WriteUserSecrets " +
                $"(or dotnet user-secrets set --id txnwatch-dev \"Entra:{key}\" <id>); elsewhere set Entra__{key}.");
        }
    }
}
