using System.Diagnostics;

namespace TxnWatch.Api.Errors;

/// <summary>
/// Every error is an RFC 9457 Problem Details body (<c>application/problem+json</c>): the same shape for a 400 from
/// validation, a 401 from JwtBearer, a 403 from a policy, a 404, a 409 and a 500. Each carries <c>instance</c> (method and
/// path) and <c>traceId</c>: the 32-hex W3C TraceId that the request's log lines carry in Splunk, so a user can quote one
/// value and support finds the request.
/// </summary>
public static class ProblemDetailsSetup
{
    public static IServiceCollection AddTxnWatchProblemDetails(this IServiceCollection services)
    {
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            var request = context.HttpContext.Request;
            context.ProblemDetails.Instance = $"{request.Method} {request.Path}";
            context.ProblemDetails.Extensions["traceId"] = Activity.Current?.TraceId.ToHexString() ?? context.HttpContext.TraceIdentifier;
        });

        // Order matters: the first handler that returns true wins. Anything none of them handles becomes a bare 500
        // (title only, no exception text) from the exception handler middleware.
        services.AddExceptionHandler<ValidationExceptionHandler>();
        services.AddExceptionHandler<BadRequestExceptionHandler>();

        // A binding failure (malformed JSON, an unknown enum value, a bad query value) throws BadHttpRequestException
        // instead of writing an empty 400, so BadRequestExceptionHandler can name the field. The default is true only in
        // Development.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

        return services;
    }
}
