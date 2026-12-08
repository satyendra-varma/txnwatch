using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Cqrs;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Alerts;

/// <summary>Which alerts a list returns. <c>Open</c> is the reviewer's queue and the default.</summary>
public enum AlertStatusFilter
{
    Open,
    Closed,
    All,
}

/// <summary>
/// <c>GET /alerts</c>'s query string, bound with <c>[AsParameters]</c>. Everything optional; the endpoint fills in the
/// defaults (Open, page 1, <c>Alerts:DefaultPageSize</c>). <c>from</c> is inclusive and <c>to</c> exclusive, on
/// <c>created_at</c>; write them in UTC with a <c>Z</c> (a <c>+</c> in a query string means a space).
/// </summary>
public sealed record ListAlertsRequest(
    [FromQuery(Name = "status")] AlertStatusFilter? Status,
    [FromQuery(Name = "rule")] string? Rule,
    [FromQuery(Name = "from")] DateTimeOffset? From,
    [FromQuery(Name = "to")] DateTimeOffset? To,
    [FromQuery(Name = "page")] int? Page,
    [FromQuery(Name = "pageSize")] int? PageSize);

/// <summary>The query: newest first, one page.</summary>
public sealed record ListAlerts(
    AlertStatusFilter Status,
    string? Rule,
    DateTimeOffset? From,
    DateTimeOffset? To,
    int Page,
    int PageSize);

/// <summary>One row of the reviewer's queue. The account id is shown in full: the reviewer is authorized to see it.</summary>
public sealed record AlertSummary(
    Guid Id,
    string RuleId,
    string AccountId,
    Guid TransactionId,
    string Reason,
    AlertStatus Status,
    DateTimeOffset CreatedAt,
    AlertOutcome? Outcome,
    DateTimeOffset? ClosedAt);

public sealed record AlertPage(IReadOnlyList<AlertSummary> Items, int Page, int PageSize, int TotalCount);

/// <summary>
/// page 1–<see cref="MaxPage"/>; pageSize 1–<c>Alerts:MaxPageSize</c>; <c>from</c> before <c>to</c> when both are given;
/// rule not blank and at most 64 characters (the column). Field names in errors are the query-string names.
/// </summary>
public sealed class ListAlertsValidator : AbstractValidator<ListAlerts>
{
    /// <summary>
    /// Offset paging reads and skips every row before the page: deep pages get slow, and the offset must fit in an int.
    /// Further back than this, narrow the window with from/to instead.
    /// </summary>
    public const int MaxPage = 10_000;

    public const int MaxRuleLength = 64;

    public ListAlertsValidator(IOptions<AlertsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var maxPageSize = options.Value.MaxPageSize;

        RuleFor(query => query.Status).IsInEnum().WithMessage("The status must be Open, Closed or All.");
        RuleFor(query => query.Page).InclusiveBetween(1, MaxPage)
            .WithMessage($"The page must be between 1 and {MaxPage}; to go further back, narrow from/to instead.");
        RuleFor(query => query.PageSize).InclusiveBetween(1, maxPageSize)
            .WithMessage($"The page size must be between 1 and {maxPageSize}.");
        RuleFor(query => query.Rule)
            .Must(rule => rule is null || (!string.IsNullOrWhiteSpace(rule) && rule.Length <= MaxRuleLength))
            .WithMessage($"The rule must not be blank, and at most {MaxRuleLength} characters.");
        RuleFor(query => query.To)
            .Must((query, to) => to!.Value > query.From!.Value)
            .When(query => query.From.HasValue && query.To.HasValue)
            .WithMessage("'to' must be later than 'from' (from is inclusive, to exclusive).");
    }
}

/// <summary>
/// LINQ only, nothing PostgreSQL-specific: the same query runs on SQLite (the unit tests, and M5). Ordered by
/// <c>created_at DESC, id DESC</c>: the id breaks ties, so a page boundary is stable.
/// <para>Simplification: offset paging. A live queue shifts pages as alerts arrive (page 2 may repeat the last row of page
/// 1). Keyset paging with an opaque cursor (<c>WHERE (created_at, id) &lt; (@c, @i)</c>) is the production answer.</para>
/// </summary>
public sealed class ListAlertsHandler(TxnWatchDbContext db) : IQueryHandler<ListAlerts, AlertPage>
{
    public async Task<AlertPage> HandleAsync(ListAlerts query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var alerts = db.Alerts.AsNoTracking();

        alerts = query.Status switch
        {
            AlertStatusFilter.Open => alerts.Where(a => a.Status == AlertStatus.Open),
            AlertStatusFilter.Closed => alerts.Where(a => a.Status == AlertStatus.Closed),
            _ => alerts,
        };

        if (query.Rule is { } rule)
        {
            alerts = alerts.Where(a => a.RuleId == rule);
        }

        // PostgreSQL's timestamptz accepts only UTC parameters (Npgsql refuses another offset).
        if (query.From is { } from)
        {
            var fromUtc = from.ToUniversalTime();
            alerts = alerts.Where(a => a.CreatedAt >= fromUtc);
        }

        if (query.To is { } to)
        {
            var toUtc = to.ToUniversalTime();
            alerts = alerts.Where(a => a.CreatedAt < toUtc);
        }

        var total = await alerts.CountAsync(cancellationToken);
        var items = await alerts
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(a => new AlertSummary(a.Id, a.RuleId, a.AccountId, a.TransactionId, a.Reason, a.Status, a.CreatedAt, a.Outcome, a.ClosedAt))
            .ToListAsync(cancellationToken);

        return new AlertPage(items, query.Page, query.PageSize, total);
    }
}
