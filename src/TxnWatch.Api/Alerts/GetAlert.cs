using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Cqrs;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Alerts;

/// <summary><c>GET /alerts/{id}</c>: one alert with everything a reviewer needs to decide.</summary>
public sealed record GetAlert(Guid AlertId);

/// <summary>
/// The alert, its transaction, the review (null while open), and the way into the logs: <c>traceId</c> and a ready-made
/// <c>splunkSearchUrl</c> (null when either is unknown).
/// </summary>
public sealed record AlertDetails(
    Guid Id,
    string RuleId,
    string AccountId,
    string Reason,
    AlertStatus Status,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Guid> RelatedTransactionIds,
    AlertTransaction Transaction,
    AlertReview? Review,
    string? TraceId,
    Uri? SplunkSearchUrl);

/// <summary>The transaction that raised the alert, and where it came from in Kafka (partition and offset).</summary>
public sealed record AlertTransaction(
    Guid Id,
    decimal Amount,
    string Currency,
    TransactionType Type,
    Channel Channel,
    string CounterpartyCountry,
    DateTimeOffset OccurredAt,
    int Partition,
    long Offset);

/// <summary>Who closed the alert, when, and what they decided. <c>closedBy.name</c> may be null (gate G3).</summary>
public sealed record AlertReview(AlertOutcome Outcome, string Reason, DateTimeOffset ClosedAt, ReviewerSummary ClosedBy);

public sealed record ReviewerSummary(Guid Oid, string? Name);

/// <summary>
/// One query: the alert joined to its transaction (the foreign key guarantees there is one). LINQ only, so it runs on
/// SQLite too. Null = no such alert (the endpoint answers 404).
/// </summary>
public sealed class GetAlertHandler(TxnWatchDbContext db, IOptions<AlertsOptions> options) : IQueryHandler<GetAlert, AlertDetails?>
{
    public async Task<AlertDetails?> HandleAsync(GetAlert query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var row = await (
                from a in db.Alerts.AsNoTracking()
                join t in db.Transactions.AsNoTracking() on a.TransactionId equals t.TransactionId
                where a.Id == query.AlertId
                select new { Alert = a, Transaction = t })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var alert = row.Alert;
        var transaction = row.Transaction;
        return new AlertDetails(
            alert.Id,
            alert.RuleId,
            alert.AccountId,
            alert.Reason,
            alert.Status,
            alert.CreatedAt,
            alert.RelatedTransactionIds,
            new AlertTransaction(
                transaction.TransactionId,
                transaction.Amount,
                transaction.Currency,
                transaction.Type,
                transaction.Channel,
                transaction.CounterpartyCountry,
                transaction.OccurredAt,
                transaction.SourcePartition,
                transaction.SourceOffset),
            Review(alert),
            alert.TraceId,
            SplunkSearchLink.For(options.Value.SplunkWebUrl, alert.TraceId));
    }

    /// <summary>The check constraint guarantees a closed alert has all of these; anything else reads as "no review".</summary>
    private static AlertReview? Review(AlertRow alert) =>
        alert is { Status: AlertStatus.Closed, Outcome: { } outcome, CloseReason: { } reason, ClosedAt: { } closedAt, ClosedByOid: { } oid }
            ? new AlertReview(outcome, reason, closedAt, new ReviewerSummary(oid, alert.ClosedByName))
            : null;
}
