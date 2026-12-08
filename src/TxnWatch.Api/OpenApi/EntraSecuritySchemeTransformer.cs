using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using TxnWatch.Api.Security;

namespace TxnWatch.Api.OpenApi;

/// <summary>
/// Tells the docs page how to get a token: an OAuth2 security scheme "Entra" with the authorization code flow against the
/// tenant's v2 endpoints, and the scopes a token for this API needs. Then a security requirement on every operation except
/// the anonymous ones, so the page sends the bearer token with each call.
/// <para>Microsoft.OpenApi 2.x types (what Microsoft.AspNetCore.OpenApi 10.0 uses): references are
/// <see cref="OpenApiSecuritySchemeReference"/> objects bound to the document, not the 1.x <c>Reference</c> property.</para>
/// </summary>
internal sealed class EntraSecuritySchemeTransformer(IOptions<EntraOptions> entraOptions) : IOpenApiDocumentTransformer, IOpenApiOperationTransformer
{
    /// <summary><c>openid</c> and <c>profile</c> so the access token carries <c>name</c> (the reviewer's readable name).</summary>
    public static readonly IReadOnlyList<string> OidcScopes = ["openid", "profile"];

    private readonly EntraOptions entra = entraOptions.Value;

    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        var scopes = new Dictionary<string, string>
        {
            [entra.ApiScope] = "Call the TxnWatch alerts API as the signed-in user",
            ["openid"] = "Sign you in",
            ["profile"] = "Your name in the token (recorded when you close an alert)",
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes[Entra.SecuritySchemeName] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Description = "Microsoft Entra ID: authorization code flow with PKCE, as the \"TxnWatch API Docs\" public client (no secret).",
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = new Uri(entra.AuthorizationUrl),
                    TokenUrl = new Uri(entra.TokenUrl),
                    Scopes = scopes,
                },
            },
        };

        return Task.CompletedTask;
    }

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Description.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
        {
            return Task.CompletedTask;
        }

        operation.Security ??= [];
        operation.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(Entra.SecuritySchemeName, context.Document)] = [entra.ApiScope, .. OidcScopes],
        });

        return Task.CompletedTask;
    }
}
