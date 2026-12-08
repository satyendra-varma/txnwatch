using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace TxnWatch.Api.Security;

/// <summary>
/// Plain <c>AddJwtBearer</c> with every validation rule written out (variation 2b). It is the JWT setup of an API with its
/// own token service, with one change: the signing keys aren't a shared secret in configuration, they come from Entra's
/// OpenID metadata (<c>{Authority}/.well-known/openid-configuration</c> → <c>jwks_uri</c>), fetched over HTTPS and
/// refreshed automatically when Entra rolls its keys.
/// </summary>
public static class EntraAuthentication
{
    /// <summary>Entra issues RS256-signed access tokens. Anything else (HS256 with a guessed key, <c>alg: none</c>) is refused.</summary>
    public static readonly IReadOnlyList<string> ValidAlgorithms = [SecurityAlgorithms.RsaSha256];

    /// <summary>How far the API's clock and Entra's may disagree. The library default is 5 minutes.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    public static IServiceCollection AddEntraJwtBearer(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<EntraOptions>()
            .Bind(configuration.GetSection(EntraOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<EntraOptions>, EntraOptionsValidator>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

        // Runs after AddJwtBearer's own configuration-section binding (Authentication:Schemes:Bearer), and replaces what
        // matters with explicit values: a fresh TokenValidationParameters drops anything bound from configuration, the
        // signing keys `dotnet user-jwts` writes there included.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<EntraOptions>, IHostEnvironment>((options, entra, environment) =>
                Configure(options, entra.Value, environment.IsDevelopment()));

        return services;
    }

    internal static void Configure(JwtBearerOptions options, EntraOptions entra, bool isDevelopment)
    {
        options.Authority = entra.Authority;
        options.MetadataAddress = entra.MetadataAddress;
        options.Audience = entra.ApiClientId;
        options.RequireHttpsMetadata = true;

        // Keep the token's claim names (scp, roles, oid) instead of mapping them to the long WS-* URIs.
        options.MapInboundClaims = false;

        // error_description in WWW-Authenticate ("The signature is invalid") helps while learning; elsewhere it tells an
        // attacker which check failed.
        options.IncludeErrorDetails = isDevelopment;
        options.SaveToken = false;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            // Single tenant: only tokens issued by this directory's v2 endpoint. A v1 token (sts.windows.net) fails here.
            ValidateIssuer = true,
            ValidIssuer = entra.Issuer,

            // Only tokens minted for this API. In a v2 token aud is the client id GUID, not api://….
            ValidateAudience = true,
            ValidAudience = entra.ApiClientId,

            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = ClockSkew,

            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidAlgorithms = ValidAlgorithms,

            // IsInRole and RequireRole read the roles claim. Identity.Name is the oid, so anything that logs
            // User.Identity.Name logs an id, never a person's name.
            RoleClaimType = Entra.Claims.Roles,
            NameClaimType = Entra.Claims.ObjectId,
        };

        options.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = context =>
            {
                // The exception type only (SecurityTokenExpiredException, SecurityTokenInvalidAudienceException, …):
                // never the token, never the exception message.
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EntraAuthentication));
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.TokenRejected(context.Exception.GetType().Name);
                }

                return Task.CompletedTask;
            },
        };
    }
}
