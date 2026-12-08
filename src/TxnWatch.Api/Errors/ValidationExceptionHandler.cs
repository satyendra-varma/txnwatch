using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace TxnWatch.Api.Errors;

/// <summary>
/// A <see cref="ValidationException"/> from the validation decorator → 400 <see cref="ValidationProblemDetails"/>: one
/// entry per field, named as the client wrote it (<c>Reason</c> → <c>reason</c>, <c>PageSize</c> → <c>pageSize</c>), the
/// same shape as <see cref="BadRequestExceptionHandler"/>'s binding errors. Invalid input is the caller's bug, so it
/// throws; "not found" and "already closed" are expected answers, so handlers return them as values.
/// </summary>
internal sealed class ValidationExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not ValidationException validation)
        {
            return false;
        }

        var problem = new ValidationProblemDetails(Errors(validation)) { Status = StatusCodes.Status400BadRequest };
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
    }

    internal static Dictionary<string, string[]> Errors(ValidationException exception) =>
        exception.Errors
            .GroupBy(failure => FieldName(failure.PropertyName), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(failure => failure.ErrorMessage).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    /// <summary><c>PageSize</c> → <c>pageSize</c>; a nested path is camel-cased per segment; a rule on the whole message → <c>body</c>.</summary>
    internal static string FieldName(string? propertyName) =>
        string.IsNullOrEmpty(propertyName)
            ? BadRequestExceptionHandler.BodyKey
            : string.Join('.', propertyName.Split('.').Select(segment => segment.Length == 0 || char.IsLower(segment[0]) ? segment : char.ToLowerInvariant(segment[0]) + segment[1..]));
}
