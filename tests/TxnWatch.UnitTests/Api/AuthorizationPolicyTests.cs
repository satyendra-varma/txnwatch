using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using TxnWatch.Api.Security;
using ApiEntra = TxnWatch.Api.Security.Entra;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// Who may do what, through a real <see cref="IAuthorizationService"/> built from <c>AddTxnWatchAuthorization</c>: the
/// policies exactly as the API registers them. A principal is built like the one JwtBearer produces: claim types kept
/// as in the token (<c>scp</c>, <c>roles</c>, <c>oid</c>), <c>roles</c> as the role claim type.
/// </summary>
public sealed class AuthorizationPolicyTests : IDisposable
{
    private const string ReaderRole = ApiEntra.Roles.Reader;
    private const string ReviewerRole = ApiEntra.Roles.Reviewer;

    private readonly ServiceProvider services = new ServiceCollection()
        .AddLogging()
        .AddTxnWatchAuthorization()
        .BuildServiceProvider();

    public void Dispose() => services.Dispose();

    /// <summary>The three policies a request can meet: the read policy, the review policy, and the fallback (no policy named).</summary>
    public enum Which
    {
        ReadAlerts,
        ReviewAlerts,
        Fallback,
        Default,
    }

    private static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());

    private static ClaimsPrincipal Authenticated(string? scp, params string[] roles)
    {
        var claims = new List<Claim> { new("oid", "f0000000-0000-4000-8000-0000000000a1") };
        if (scp is not null)
        {
            claims.Add(new Claim("scp", scp));
        }

        claims.AddRange(roles.Select(role => new Claim("roles", role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", nameType: "oid", roleType: "roles"));
    }

    private async Task<bool> AllowedAsync(ClaimsPrincipal user, Which which)
    {
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var policy = which switch
        {
            Which.ReadAlerts => await provider.GetPolicyAsync(ApiEntra.Policies.ReadAlerts),
            Which.ReviewAlerts => await provider.GetPolicyAsync(ApiEntra.Policies.ReviewAlerts),
            Which.Fallback => await provider.GetFallbackPolicyAsync(),
            _ => await provider.GetDefaultPolicyAsync(),
        };

        Assert.NotNull(policy);
        var result = await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, null, policy);
        return result.Succeeded;
    }

    public static TheoryData<string, string?, string[], bool, bool, bool> Matrix() => new()
    {
        // case, scp, roles, ReadAlerts, ReviewAlerts, default/fallback
        { "authenticated, no scope, no role", null, [], false, false, false },
        { "scope only", "Alerts.Access", [], false, false, true },
        { "scope + Reader", "Alerts.Access", [ReaderRole], true, false, true },
        { "scope + Reviewer", "Alerts.Access", [ReviewerRole], true, true, true },
        { "scope + Reader and Reviewer", "Alerts.Access", [ReaderRole, ReviewerRole], true, true, true },
        { "Reader without scp (app-only style)", null, [ReaderRole], false, false, false },
        { "Reviewer without scp (app-only style)", null, [ReviewerRole], false, false, false },
        { "scp with other scopes only, Reviewer", "openid profile", [ReviewerRole], false, false, false },
        { "scp with Alerts.Access among others, Reader", "openid Alerts.Access", [ReaderRole], true, false, true },
        { "scp with Alerts.Access among others, Reviewer", "openid Alerts.Access profile", [ReviewerRole], true, true, true },
        { "scp that only looks similar", "Alerts.Access.Extra alerts.access", [ReviewerRole], false, false, false },
        { "empty scp", "", [ReviewerRole], false, false, false },
        { "scope + an unknown role", "Alerts.Access", ["Alerts.Admin"], false, false, true },
        { "scope + role names in another case", "Alerts.Access", ["alerts.reviewer"], false, false, true },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task AnAuthenticatedUser_IsAllowedExactlyWhatItsScopeAndRolesGrant(string name, string? scp, string[] roles, bool read, bool review, bool fallback)
    {
        var user = Authenticated(scp, roles);

        Assert.True(read == await AllowedAsync(user, Which.ReadAlerts), $"{name}: ReadAlerts");
        Assert.True(review == await AllowedAsync(user, Which.ReviewAlerts), $"{name}: ReviewAlerts");
        Assert.True(fallback == await AllowedAsync(user, Which.Fallback), $"{name}: fallback");
        Assert.True(fallback == await AllowedAsync(user, Which.Default), $"{name}: default");
    }

    [Theory]
    [InlineData(Which.ReadAlerts)]
    [InlineData(Which.ReviewAlerts)]
    [InlineData(Which.Fallback)]
    [InlineData(Which.Default)]
    public async Task NoIdentity_IsAllowedNothing(Which which) =>
        Assert.False(await AllowedAsync(Anonymous(), which));

    [Theory]
    [InlineData(Which.ReadAlerts)]
    [InlineData(Which.ReviewAlerts)]
    [InlineData(Which.Fallback)]
    public async Task AnIdentityWithoutAnAuthenticationType_IsNotAuthenticated_EvenWithScopeAndRole(Which which)
    {
        // Claims alone aren't a login: IsAuthenticated needs an authentication type.
        var identity = new ClaimsIdentity([new Claim("scp", "Alerts.Access"), new Claim("roles", ReviewerRole)], authenticationType: null, nameType: "oid", roleType: "roles");

        Assert.False(await AllowedAsync(new ClaimsPrincipal(identity), which));
    }

    [Fact]
    public async Task TheFallbackPolicy_IsSet_SoANewEndpointCannotBePublicByAccident()
    {
        var fallback = await services.GetRequiredService<IAuthorizationPolicyProvider>().GetFallbackPolicyAsync();

        Assert.NotNull(fallback);
        Assert.Contains(fallback.Requirements, r => r is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);
        Assert.Contains(fallback.Requirements, r => r is ScopeRequirement { Scope: ApiEntra.Scope });
    }

    [Fact]
    public async Task EveryPolicy_RequiresTheScope()
    {
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var name in new[] { ApiEntra.Policies.ReadAlerts, ApiEntra.Policies.ReviewAlerts })
        {
            var policy = await provider.GetPolicyAsync(name);
            Assert.NotNull(policy);
            Assert.Contains(policy.Requirements, r => r is ScopeRequirement { Scope: ApiEntra.Scope });
        }
    }
}
