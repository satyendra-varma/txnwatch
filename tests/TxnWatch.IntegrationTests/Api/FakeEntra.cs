using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// A stand-in for Microsoft Entra, in the test project only. Real Entra can't be signed into automatically (the test users
/// have MFA), so the tests mint v2-style tokens with a key generated in memory for this run, and the test host trusts that
/// key through ONE override: <c>JwtBearerOptions.ConfigurationManager</c> (where the signing keys come from). Audience,
/// issuer, lifetime and algorithm rules stay the production ones, so every 401 below is the real validator saying no.
/// All IDs are obviously fake. The private keys never touch disk and never leave this process.
/// </summary>
internal static class FakeEntra
{
    public const string TenantId = "f0000000-0000-4000-8000-000000000001";
    public const string ApiClientId = "f0000000-0000-4000-8000-000000000002";
    public const string DocsClientId = "f0000000-0000-4000-8000-000000000003";
    public const string OtherTenantId = "f0000000-0000-4000-8000-000000000004";

    /// <summary>The same <c>kid</c> on every key: a forged token claims the real key's id and fails on the signature itself.</summary>
    public const string KeyId = "fake-entra-key-1";

    public static readonly string Issuer = $"https://login.microsoftonline.com/{TenantId}/v2.0";

    private static readonly RSA TrustedRsa = RSA.Create(2048);
    private static readonly RSA UntrustedRsa = RSA.Create(2048);

    /// <summary>What the API trusts: the public half only, as Entra's JWKS publishes.</summary>
    public static readonly RsaSecurityKey PublicKey = new(PublicOnly(TrustedRsa)) { KeyId = KeyId };

    public static readonly SigningCredentials Trusted = new(new RsaSecurityKey(TrustedRsa) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256);

    /// <summary>A different RSA key under the trusted key's id: what an attacker can do.</summary>
    public static readonly SigningCredentials Untrusted = new(new RsaSecurityKey(UntrustedRsa) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256);

    private static RSA PublicOnly(RSA rsa)
    {
        var publicKey = RSA.Create();
        publicKey.ImportParameters(rsa.ExportParameters(includePrivateParameters: false));
        return publicKey;
    }

    /// <summary>
    /// Replaces ONLY the source of signing keys: a static configuration holding this issuer and the trusted public key,
    /// where production fetches the tenant's OpenID metadata over HTTPS. Nothing else in the validation changes.
    /// </summary>
    public static IServiceCollection TrustFakeEntraKey(this IServiceCollection services)
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
        configuration.SigningKeys.Add(PublicKey);

        return services.PostConfigure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme,
            options => options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration));
    }
}

/// <summary>How a test token is signed.</summary>
internal enum Signing
{
    /// <summary>RS256 with the key the API trusts.</summary>
    Trusted,

    /// <summary>RS256 with another RSA key (under the trusted key's <c>kid</c>).</summary>
    OtherKey,

    /// <summary>HS256 with <see cref="FakeToken.SymmetricKey"/>: the algorithm-confusion attempt.</summary>
    Hs256,

    /// <summary><c>alg: none</c>, no signature.</summary>
    None,
}

/// <summary>
/// A v2 access token with a knob for each failure. Defaults are a valid token for a signed-in reviewer: right audience,
/// issuer and tenant, scope <c>Alerts.Access</c>, the Reviewer role, valid for an hour. Change one thing, and exactly that
/// check fails.
/// </summary>
internal sealed class FakeToken
{
    /// <summary>A name that can't be mistaken for anything else in a log: the log test searches for it.</summary>
    public const string DistinctiveName = "Zephyrine Quuxbert-Fakename";

    public const string DistinctiveUsername = "zephyrine.quuxbert@fake-entra.example.test";

    public string? Audience { get; set; } = FakeEntra.ApiClientId;

    public string? Issuer { get; set; } = FakeEntra.Issuer;

    public string? TenantId { get; set; } = FakeEntra.TenantId;

    /// <summary>The <c>oid</c> claim as text, so a test can send an invalid one. Null leaves the claim out.</summary>
    public string? Oid { get; set; } = Guid.NewGuid().ToString();

    public string? Name { get; set; } = DistinctiveName;

    public string? PreferredUsername { get; set; } = DistinctiveUsername;

    /// <summary>The <c>scp</c> claim (space-separated). Null leaves it out, as in an app-only token.</summary>
    public string? Scope { get; set; } = "Alerts.Access openid profile";

    public string[] Roles { get; set; } = [];

    public string? Version { get; set; } = "2.0";

    /// <summary>Seconds from now: negative = in the past.</summary>
    public int NotBeforeSeconds { get; set; } = -30;

    public int IssuedAtSeconds { get; set; } = -30;

    /// <summary>Null leaves <c>exp</c> out.</summary>
    public int? ExpiresSeconds { get; set; } = 3600;

    public Signing Signing { get; set; } = Signing.Trusted;

    /// <summary>The symmetric key an HS256 token is signed with (the test for production config uses the same bytes).</summary>
    public SecurityKey SymmetricKey { get; set; } = DefaultSymmetricKey;

    public static readonly SymmetricSecurityKey DefaultSymmetricKey = new(RandomNumberGenerator.GetBytes(32));

    public static FakeToken Reader(string? oid = null) => new() { Roles = [TxnWatch.Api.Security.Entra.Roles.Reader], Oid = oid ?? Guid.NewGuid().ToString() };

    public static FakeToken Reviewer(string? oid = null, string? name = DistinctiveName) =>
        new() { Roles = [TxnWatch.Api.Security.Entra.Roles.Reviewer], Oid = oid ?? Guid.NewGuid().ToString(), Name = name };

    public string Build()
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new Dictionary<string, object?>();
        Add(payload, "iss", Issuer);
        Add(payload, "aud", Audience);
        Add(payload, "tid", TenantId);
        Add(payload, "oid", Oid);
        Add(payload, "name", Name);
        Add(payload, "preferred_username", PreferredUsername);
        Add(payload, "scp", Scope);
        if (Roles.Length > 0)
        {
            payload["roles"] = Roles;
        }

        Add(payload, "ver", Version);
        payload["iat"] = now.AddSeconds(IssuedAtSeconds).ToUnixTimeSeconds();
        payload["nbf"] = now.AddSeconds(NotBeforeSeconds).ToUnixTimeSeconds();
        if (ExpiresSeconds is { } expires)
        {
            payload["exp"] = now.AddSeconds(expires).ToUnixTimeSeconds();
        }
        var json = JsonSerializer.Serialize(payload);

        return Signing switch
        {
            Signing.Trusted => new JsonWebTokenHandler().CreateToken(json, FakeEntra.Trusted),
            Signing.OtherKey => new JsonWebTokenHandler().CreateToken(json, FakeEntra.Untrusted),
            Signing.Hs256 => new JsonWebTokenHandler().CreateToken(json, new SigningCredentials(SymmetricKey, SecurityAlgorithms.HmacSha256)),
            _ => Unsigned(json),
        };
    }

    public override string ToString() => $"FakeToken(signing {Signing})"; // never the token itself

    private static void Add(Dictionary<string, object?> payload, string name, string? value)
    {
        if (value is not null)
        {
            payload[name] = value;
        }
    }

    private static string Unsigned(string payloadJson) =>
        $"{Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payloadJson))}.";
}
