using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TxnWatch.Api.Cqrs;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// The shape of the whole API, read from the built host rather than from the code that built it: which endpoints are
/// anonymous (an explicit list), that every other one refuses a caller without a token, and that every handler an endpoint
/// asks for is registered and wrapped in its validation decorator.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class EndpointPolicyTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    /// <summary>The anonymous endpoints, written out: a new one must be added here on purpose. (Development adds the docs page: see DocsPageTests.)</summary>
    private static readonly string[] AnonymousAllowlist = ["/health/live", "/health/ready"];

    private List<RouteEndpoint> Endpoints() =>
        [.. Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()];

    private static string Method(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is { HttpMethods: [var method, ..] } ? method : "GET";

    /// <summary>The route as written, without the trailing slash a group's empty member leaves (<c>/alerts/</c>).</summary>
    private static string Path(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText!.TrimEnd('/');

    private static string UrlFor(RouteEndpoint endpoint) =>
        RouteParameter().Replace(endpoint.RoutePattern.RawText!, Guid.NewGuid().ToString());

    private static bool IsAnonymous(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

    [Fact]
    public void TheAnonymousEndpoints_AreExactlyTheAllowlist()
    {
        var anonymous = Endpoints().Where(IsAnonymous).Select(Path).Order().ToArray();

        Assert.Equal(AnonymousAllowlist.Order(), anonymous);
    }

    [Fact]
    public void TheApiHasItsThreeAlertEndpoints()
    {
        // Guards the test below against passing on an empty list.
        var protectedEndpoints = Endpoints().Where(e => !IsAnonymous(e)).Select(e => $"{Method(e)} {Path(e)}").Order().ToArray();

        Assert.Equal(["GET /alerts", "GET /alerts/{id:guid}", "POST /alerts/{id:guid}/close"], protectedEndpoints);
    }

    [Fact]
    public async Task EveryEndpointOutsideTheAllowlist_Returns401_WithoutAToken()
    {
        using var client = Factory.CreateClient();

        foreach (var endpoint in Endpoints().Where(e => !AnonymousAllowlist.Contains(Path(e))))
        {
            var response = await SendAsync(client, new HttpMethod(Method(endpoint)), UrlFor(endpoint));

            Assert.True(
                response.StatusCode == HttpStatusCode.Unauthorized,
                $"{Method(endpoint)} {Path(endpoint)} answered {(int)response.StatusCode} without a token.");
        }
    }

    [Fact]
    public async Task EveryEndpointOutsideTheAllowlist_RefusesATokenWithoutTheScope_With403()
    {
        // Authenticated but not authorized: the same wall, one step further in.
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer();
        token.Scope = "openid";

        foreach (var endpoint in Endpoints().Where(e => !AnonymousAllowlist.Contains(Path(e))))
        {
            var response = await SendAsync(client, new HttpMethod(Method(endpoint)), UrlFor(endpoint), token.Build());

            Assert.True(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"{Method(endpoint)} {Path(endpoint)} answered {(int)response.StatusCode} to a token without the scope.");
        }
    }

    [Fact]
    public async Task TheFallbackPolicy_IsSetOnTheBuiltHost()
    {
        var fallback = await Factory.Services.GetRequiredService<IAuthorizationPolicyProvider>().GetFallbackPolicyAsync();

        Assert.NotNull(fallback);
        Assert.NotEmpty(fallback.Requirements);
    }

    [Fact]
    public void EveryHandlerTheEndpointsAskFor_IsRegistered_AndIsTheValidatingDecorator()
    {
        var handlerTypes = Endpoints()
            .Select(e => e.Metadata.GetMetadata<MethodInfo>())
            .OfType<MethodInfo>()
            .SelectMany(m => m.GetParameters())
            .Select(p => p.ParameterType)
            .Where(IsHandlerInterface)
            .Distinct()
            .ToList();

        // Three endpoints, three handlers: a forgotten registration line fails here, not on a reviewer's first request.
        Assert.Equal(3, handlerTypes.Count);

        using var scope = Factory.Services.CreateScope();
        foreach (var type in handlerTypes)
        {
            var handler = scope.ServiceProvider.GetService(type);
            Assert.True(handler is not null, $"{type.Name} is not registered.");

            var decorator = handler.GetType();
            Assert.True(
                decorator.IsGenericType && decorator.GetGenericTypeDefinition() is var definition
                    && (definition == typeof(ValidatingQueryHandler<,>) || definition == typeof(ValidatingCommandHandler<,>)),
                $"{type.Name} resolves as {decorator.Name}, not as a validating decorator.");

            var inner = decorator.GetProperty("Inner")!.GetValue(handler);
            Assert.NotNull(inner);
            Assert.True(
                !inner.GetType().IsGenericType || !inner.GetType().Name.StartsWith("Validating", StringComparison.Ordinal),
                $"{type.Name}'s inner handler is another decorator.");
            Assert.True(type.IsInstanceOfType(inner), $"{type.Name}'s inner handler is a {inner.GetType().Name}.");
        }
    }

    [Fact]
    public void TheHandlers_AreScoped_OnePerRequest()
    {
        using var first = Factory.Services.CreateScope();
        using var second = Factory.Services.CreateScope();
        var type = typeof(IQueryHandler<,>).MakeGenericType(typeof(TxnWatch.Api.Alerts.ListAlerts), typeof(TxnWatch.Api.Alerts.AlertPage));

        var a1 = first.ServiceProvider.GetRequiredService(type);
        var a2 = first.ServiceProvider.GetRequiredService(type);
        var b = second.ServiceProvider.GetRequiredService(type);

        Assert.Same(a1, a2);
        Assert.NotSame(a1, b);
    }

    private static bool IsHandlerInterface(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() is var definition
            && (definition == typeof(IQueryHandler<,>) || definition == typeof(ICommandHandler<,>));

    [GeneratedRegex(@"\{[^}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteParameter();
}
