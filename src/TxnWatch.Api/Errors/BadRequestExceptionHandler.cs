using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace TxnWatch.Api.Errors;

/// <summary>
/// Minimal APIs' binding failures (<c>ThrowOnBadRequest = true</c>) arrive here as <see cref="BadHttpRequestException"/>.
/// The response is a 400 <see cref="ValidationProblemDetails"/> whose <c>errors</c> name the field, the same shape as a
/// FluentValidation failure, so a client handles every 400 one way:
/// <list type="bullet">
/// <item>a query or route value that doesn't parse (<c>pageSize=abc</c>, <c>status=Foo</c>) → the parameter's name;</item>
/// <item>a JSON body that doesn't bind → the JSON path of the bad member (<c>$.outcome</c> → <c>outcome</c>), including
/// a member the request type doesn't have (<c>closedBy</c>: who and when come from the token and the clock).</item>
/// </list>
/// Other statuses the framework raises this way (415 wrong content type, 413 too large) keep their status.
/// </summary>
internal sealed partial class BadRequestExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    /// <summary>The key for an error about the body as a whole (malformed JSON, an empty body).</summary>
    public const string BodyKey = "body";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException badRequest)
        {
            return false;
        }

        var (field, message) = Describe(badRequest);
        var problem = new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] })
        {
            Status = badRequest.StatusCode,
        };

        httpContext.Response.StatusCode = badRequest.StatusCode;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
    }

    internal static (string Field, string Message) Describe(BadHttpRequestException exception)
    {
        if (exception.InnerException is JsonException json)
        {
            var field = FieldFromJsonPath(json.Path);
            if (json.Message.Contains("could not be mapped to any .NET member", StringComparison.Ordinal))
            {
                return (field, "This request has no such field. Who closed an alert and when come from your token and the clock, never from the body.");
            }

            return field == BodyKey
                ? (field, "The request body is not valid JSON for this request.")
                : (field, "The value is not valid for this field.");
        }

        var parameter = ParameterName().Match(exception.Message);
        if (parameter.Success)
        {
            var name = CamelCase(parameter.Groups["name"].Value);
            return exception.Message.StartsWith("Required parameter", StringComparison.Ordinal)
                ? (name, "A value is required.")
                : (name, "The value is not valid for this field.");
        }

        return (BodyKey, exception.StatusCode == StatusCodes.Status400BadRequest ? "The request could not be read." : exception.Message);
    }

    /// <summary><c>$.outcome</c> → <c>outcome</c>; <c>$</c> or nothing → <c>body</c>.</summary>
    internal static string FieldFromJsonPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
        {
            return BodyKey;
        }

        var trimmed = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$');
        return CamelCase(trimmed);
    }

    private static string CamelCase(string name) =>
        name.Length == 0 || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>Framework text: <c>Failed to bind parameter "int PageSize" from "abc".</c> / <c>Required parameter "Guid id" was not provided…</c>.</summary>
    [GeneratedRegex("parameter \"(?:[^\"]* )?(?<name>[A-Za-z_][A-Za-z0-9_]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();
}
