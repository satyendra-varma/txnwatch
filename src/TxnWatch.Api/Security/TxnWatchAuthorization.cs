using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace TxnWatch.Api.Security;

/// <summary>
/// Who may do what. Every policy requires an authenticated user and the delegated scope; the read and review policies add
/// a role. The fallback policy applies to every endpoint that names no policy, so a new endpoint can't be public by
/// accident: anonymous endpoints are an explicit allowlist (<c>AllowAnonymous</c> on health and the Development docs).
/// </summary>
public static class TxnWatchAuthorization
{
    public static IServiceCollection AddTxnWatchAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<IAuthorizationHandler, ScopeAuthorizationHandler>();

        var apiAccess = ApiAccess().Build();
        services.AddAuthorizationBuilder()
            .SetDefaultPolicy(apiAccess)
            .SetFallbackPolicy(apiAccess)
            .AddPolicy(Entra.Policies.ReadAlerts, ApiAccess().RequireRole(Entra.Roles.Reader, Entra.Roles.Reviewer).Build())
            .AddPolicy(Entra.Policies.ReviewAlerts, ApiAccess().RequireRole(Entra.Roles.Reviewer).Build());

        return services;
    }

    /// <summary>A signed-in user whose token was issued for this API's scope.</summary>
    private static AuthorizationPolicyBuilder ApiAccess() =>
        new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new ScopeRequirement(Entra.Scope));
}

/// <summary>The token's <c>scp</c> claim contains <see cref="Scope"/>.</summary>
public sealed class ScopeRequirement(string scope) : IAuthorizationRequirement
{
    public string Scope { get; } = scope;
}

/// <summary>
/// <c>scp</c> is one space-separated string (<c>"Alerts.Access openid"</c>). An app-only token (client credentials) has
/// roles but no <c>scp</c> at all, so it fails here: a 403, by design (service-to-service isn't built).
/// </summary>
public sealed class ScopeAuthorizationHandler : AuthorizationHandler<ScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        var granted = context.User.FindAll(Entra.Claims.Scope)
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(requirement.Scope, StringComparer.Ordinal);

        if (granted)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
