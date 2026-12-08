using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Cqrs;
using TxnWatch.Api.Security;
using TxnWatch.Domain.Rules;

namespace TxnWatch.Api.Alerts;

/// <summary>
/// The <c>/alerts</c> group. Every endpoint in it needs policy <see cref="Entra.Policies.ReadAlerts"/> (a reader or a
/// reviewer); closing also needs <see cref="Entra.Policies.ReviewAlerts"/>. Endpoints stay thin: bind, build the query or
/// command, call the handler (behind its validation decorator), map the result to a status code.
/// </summary>
public static class AlertsEndpoints
{
    public static RouteGroupBuilder MapAlerts(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/alerts")
            .RequireAuthorization(Entra.Policies.ReadAlerts)
            .WithTags("Alerts")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapGet(string.Empty, ListAsync)
            .WithName("ListAlerts")
            .WithSummary("List alerts, newest first")
            .WithDescription("Filters: status (Open, Closed or All; default Open), rule, from (inclusive) and to (exclusive) on created_at. Paged: page from 1, pageSize up to Alerts:MaxPageSize.")
            .ProducesValidationProblem();

        group.MapGet("/{id:guid}", GetAsync)
            .WithName("GetAlert")
            .WithSummary("One alert, its transaction, its review, and a link to its trace in Splunk")
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Both policies apply: the group's ReadAlerts and this one. A reader is refused here (403) before the body is read.
        group.MapPost("/{id:guid}/close", CloseAsync)
            .RequireAuthorization(Entra.Policies.ReviewAlerts)
            .WithName("CloseAlert")
            .WithSummary("Close an open alert (reviewers only)")
            .WithDescription("Body: outcome (FalsePositive or Escalated) and reason (10–1000 characters). Who and when come from your token and the server's clock. 409 if the alert is already closed, with who closed it and when.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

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

    private static async Task<Results<Ok<AlertDetails>, ProblemHttpResult>> GetAsync(
        Guid id,
        [FromServices] IQueryHandler<GetAlert, AlertDetails?> handler,
        CancellationToken cancellationToken)
    {
        var alert = await handler.HandleAsync(new GetAlert(id), cancellationToken);
        return alert is null ? AlertNotFound(id) : TypedResults.Ok(alert);
    }

    private static async Task<Results<Ok<ClosedAlertResponse>, ProblemHttpResult>> CloseAsync(
        Guid id,
        [FromBody] CloseAlertRequest body,
        HttpContext context,
        [FromServices] ICommandHandler<CloseAlert, CloseAlertResult> handler,
        [FromServices] ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        // Who comes from the validated token, never from the body. No usable oid → nothing to record as "closed by".
        var reviewer = Reviewer.FromPrincipal(context.User);
        if (reviewer is null)
        {
            loggers.CreateLogger(typeof(AlertsEndpoints)).TokenWithoutObjectId(id);
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Forbidden",
                detail: "Your token has no user object id (oid), so the close can't record who made it.");
        }

        var result = await handler.HandleAsync(new CloseAlert(id, body.Outcome, body.Reason, reviewer), cancellationToken);
        return result switch
        {
            CloseAlertResult.Closed closed => TypedResults.Ok(new ClosedAlertResponse(
                closed.AlertId,
                AlertStatus.Closed,
                closed.Outcome,
                closed.ClosedAt,
                new ReviewerSummary(closed.ClosedBy.Oid, closed.ClosedBy.Name))),
            CloseAlertResult.NotFound => AlertNotFound(id),
            CloseAlertResult.AlreadyClosed already => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Alert already closed",
                detail: $"Alert {already.AlertId} was closed as {already.Outcome} at {already.ClosedAt:O}.",
                extensions: new Dictionary<string, object?>
                {
                    ["closedBy"] = new ReviewerSummary(already.ClosedByOid, already.ClosedByName),
                    ["closedAt"] = already.ClosedAt,
                    ["outcome"] = already.Outcome,
                }),
            _ => throw new InvalidOperationException($"Unexpected close result {result.GetType().Name}."),
        };
    }

    private static ProblemHttpResult AlertNotFound(Guid id) =>
        TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Alert not found", detail: $"There is no alert {id}.");
}
