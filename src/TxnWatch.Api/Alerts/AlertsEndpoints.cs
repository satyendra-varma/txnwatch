using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Cqrs;
using TxnWatch.Api.Security;

namespace TxnWatch.Api.Alerts;

/// <summary>
/// The <c>/alerts</c> group. Every endpoint in it needs policy <see cref="Entra.Policies.ReadAlerts"/> (a reader or a
/// reviewer). Endpoints stay thin: bind, build the query or command, call the handler, map the result to a status code.
/// </summary>
public static class AlertsEndpoints
{
    public static RouteGroupBuilder MapAlerts(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/alerts")
            .RequireAuthorization(Entra.Policies.ReadAlerts)
            .WithTags("Alerts");

        group.MapGet(string.Empty, ListAsync)
            .WithName("ListAlerts")
            .WithSummary("List alerts, newest first")
            .WithDescription("Filters: status (Open, Closed or All; default Open), rule, from (inclusive) and to (exclusive) on created_at. Paged: page from 1, pageSize up to Alerts:MaxPageSize.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return group;
    }

    private static async Task<Ok<AlertPage>> ListAsync(
        [AsParameters] ListAlertsRequest request,
        [FromServices] IQueryHandler<ListAlerts, AlertPage> handler,
        [FromServices] IOptions<AlertsOptions> options,
        CancellationToken cancellationToken)
    {
        var query = new ListAlerts(
            request.Status ?? AlertStatusFilter.Open,
            request.Rule,
            request.From,
            request.To,
            request.Page ?? 1,
            request.PageSize ?? options.Value.DefaultPageSize);

        return TypedResults.Ok(await handler.HandleAsync(query, cancellationToken));
    }
}
