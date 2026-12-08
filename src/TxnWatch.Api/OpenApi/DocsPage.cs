using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using TxnWatch.Api.Security;

namespace TxnWatch.Api.OpenApi;

/// <summary>
/// The docs page, Development only: the OpenAPI document at <c>/openapi/v1.json</c> and Scalar's interactive reference at
/// <c>/scalar/v1</c>, both anonymous (the fallback policy would otherwise demand a token to read the page that gets you
/// one). Scalar signs in as the "TxnWatch API Docs" public client with the authorization code flow and PKCE (SHA-256):
/// the browser proves it started the flow with a one-time code verifier instead of a client secret, which a web page
/// can't keep.
/// <para>
/// The redirect URI is set explicitly to <c>{scheme}://{host}/scalar/v1</c>. Scalar's default is the page's own URL
/// (<c>origin + pathname</c>, read from its 3.4.3 bundle), so opening <c>/scalar/</c> instead of <c>/scalar/v1</c> would send
/// a URI Entra doesn't know (AADSTS50011). It must equal the SPA redirect URI registered on "TxnWatch API Docs"
/// (<c>scripts/entra/txnwatch-entra.json</c>: <c>https://localhost:{apiPort}{redirectPath}</c>).
/// </para>
/// <para>
/// Nothing leaves the machine except the sign-in itself: Scalar's telemetry and its AI chat ("Agent Scalar", which reads
/// the API description) are off, and the developer-tools toolbar, which advertises Scalar's paid hosting, is hidden.
/// </para>
/// </summary>
public static class DocsPage
{
    public const string OpenApiPath = "/openapi/v1.json";

    public const string ScalarPath = "/scalar/v1";

    public static IServiceCollection AddTxnWatchOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer<EntraSecuritySchemeTransformer>();
            options.AddOperationTransformer<EntraSecuritySchemeTransformer>();
        });
        return services;
    }

    public static IEndpointRouteBuilder MapTxnWatchDocs(this IEndpointRouteBuilder app)
    {
        var entra = app.ServiceProvider.GetRequiredService<IOptions<EntraOptions>>().Value;

        app.MapOpenApi().AllowAnonymous();
        app.MapScalarApiReference((options, context) => options
                .WithTitle("TxnWatch API")
                .DisableTelemetry()
                .DisableAgent()
                .HideDeveloperTools()
                .AddPreferredSecuritySchemes(Entra.SecuritySchemeName)
                .AddAuthorizationCodeFlow(Entra.SecuritySchemeName, flow =>
                {
                    flow.ClientId = entra.DocsClientId;
                    flow.Pkce = Pkce.Sha256;
                    flow.SelectedScopes = [entra.ApiScope, .. EntraSecuritySchemeTransformer.OidcScopes];
                    flow.RedirectUri = $"{context.Request.Scheme}://{context.Request.Host}{ScalarPath}";
                }))
            .AllowAnonymous();

        // Browsers ask every page's origin for /favicon.ico. Without this, the fallback policy answers 401 and each page
        // load logs one: noise. 204 = "no icon", anonymous, Development only like the page itself.
        app.MapGet("/favicon.ico", () => TypedResults.NoContent()).AllowAnonymous().ExcludeFromDescription();

        return app;
    }
}
