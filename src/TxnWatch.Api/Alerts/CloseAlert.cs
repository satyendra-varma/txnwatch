using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TxnWatch.Api.Cqrs;
using TxnWatch.Api.Security;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Alerts;

/// <summary>
/// <c>POST /alerts/{id}/close</c>'s body: what the reviewer decided and why. Nothing else: who and when come from the
/// token and the clock. A body that carries any other member (<c>closedBy</c>, <c>closedAt</c>) is refused with a 400
/// naming it, instead of being silently ignored, so a client can't believe it set them.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CloseAlertRequest(AlertOutcome? Outcome, string? Reason);

/// <summary>The command. <see cref="By"/> is the signed-in reviewer, from the validated token.</summary>
public sealed record CloseAlert(Guid AlertId, AlertOutcome? Outcome, string? Reason, Reviewer By);

/// <summary>
/// What closing can come to. "Not found" and "already closed" are expected answers, not errors, so they are values the
/// endpoint maps to 404 and 409; only invalid input throws (the decorator's 400).
/// </summary>
public abstract record CloseAlertResult
{
    private CloseAlertResult()
    {
    }

    /// <summary>This request closed it. <see cref="ClosedAt"/> is the stored value (microseconds).</summary>
    public sealed record Closed(Guid AlertId, AlertOutcome Outcome, DateTimeOffset ClosedAt, Reviewer ClosedBy) : CloseAlertResult;

    public sealed record NotFound(Guid AlertId) : CloseAlertResult;

    /// <summary>Someone closed it first (maybe a second ago, in a race): who, when, and what they decided.</summary>
    public sealed record AlreadyClosed(Guid AlertId, Guid ClosedByOid, string? ClosedByName, DateTimeOffset ClosedAt, AlertOutcome Outcome) : CloseAlertResult;
}

/// <summary>The 200 body: the alert's new state.</summary>
public sealed record ClosedAlertResponse(Guid Id, AlertStatus Status, AlertOutcome Outcome, DateTimeOffset ClosedAt, ReviewerSummary ClosedBy);

/// <summary>
/// Outcome required (FalsePositive or Escalated). Reason required, 10–1000 characters once leading and trailing spaces
/// are trimmed: long enough to say something an auditor can read, short enough for the column.
/// </summary>
public sealed class CloseAlertValidator : AbstractValidator<CloseAlert>
{
    public const int MinReasonLength = 10;

    public const int MaxReasonLength = TxnWatchDbContext.CloseReasonMaxLength;

    public CloseAlertValidator()
    {
        RuleFor(command => command.Outcome)
            .NotNull().WithMessage("An outcome is required: FalsePositive or Escalated.")
            .IsInEnum().WithMessage("The outcome must be FalsePositive or Escalated.");

        RuleFor(command => command.Reason)
            .Cascade(CascadeMode.Stop)
            .Must(reason => !string.IsNullOrWhiteSpace(reason)).WithMessage("A reason is required.")
            .Must(reason => reason!.Trim().Length is >= MinReasonLength and <= MaxReasonLength)
            .WithMessage($"The reason must be {MinReasonLength} to {MaxReasonLength} characters long (leading and trailing spaces don't count).");
    }
}

/// <summary>
/// Closes an alert exactly once, however many reviewers try at the same moment.
/// <list type="number">
/// <item>Read the alert (one row, no lock): unknown → NotFound; already Closed → AlreadyClosed. Neither writes anything.
/// The read also gets the alert's TraceId for the log line.</item>
/// <item>The decision: <c>UPDATE alerts SET … WHERE id = @id AND status = 'Open'</c>. PostgreSQL locks the row for the
/// first UPDATE; a second one waits, then re-checks <c>status = 'Open'</c> on the committed row (READ COMMITTED) and matches
/// 0 rows. 1 row → this request closed it.</item>
/// <item>0 rows → someone won the race between steps 1 and 2: re-read who and when → AlreadyClosed.</item>
/// </list>
/// The guard is the business rule itself ("only an open alert can be closed"): no version column, and no transaction
/// around the steps, because step 2 alone decides. SQLite (tests, M5) gets the same answer: it runs one writer at a time.
/// </summary>
public sealed class CloseAlertHandler(TxnWatchDbContext db, TimeProvider time, ILogger<CloseAlertHandler> logger)
    : ICommandHandler<CloseAlert, CloseAlertResult>
{
    public async Task<CloseAlertResult> HandleAsync(CloseAlert command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // The decorator validated these; a direct caller that skipped it gets an exception, not a half-closed alert.
        var outcome = command.Outcome ?? throw new ArgumentException("Outcome is required.", nameof(command));
        var reason = command.Reason?.Trim() ?? throw new ArgumentException("Reason is required.", nameof(command));

        var before = await db.Alerts.AsNoTracking()
            .Where(a => a.Id == command.AlertId)
            .Select(a => new { a.Status, a.TraceId })
            .SingleOrDefaultAsync(cancellationToken);

        if (before is null)
        {
            return new CloseAlertResult.NotFound(command.AlertId);
        }

        if (before.Status == AlertStatus.Open)
        {
            // The stored precision (µs), so the 200 response equals what a later GET returns.
            DateTimeOffset? closedAt = PostgresPrecision.ToMicroseconds(time.GetUtcNow());
            var updated = await db.Alerts
                .Where(a => a.Id == command.AlertId && a.Status == AlertStatus.Open)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(a => a.Status, AlertStatus.Closed)
                        .SetProperty(a => a.ClosedAt, closedAt)
                        .SetProperty(a => a.ClosedByOid, command.By.Oid)
                        .SetProperty(a => a.ClosedByName, command.By.Name)
                        .SetProperty(a => a.Outcome, outcome)
                        .SetProperty(a => a.CloseReason, reason),
                    cancellationToken);

            if (updated == 1)
            {
                logger.AlertClosed(command.AlertId, outcome, command.By.Oid, before.TraceId, reason.Length);
                return new CloseAlertResult.Closed(command.AlertId, outcome, closedAt.Value, command.By);
            }
        }

        var after = await db.Alerts.AsNoTracking()
            .Where(a => a.Id == command.AlertId)
            .Select(a => new { a.Status, a.ClosedByOid, a.ClosedByName, a.ClosedAt, a.Outcome })
            .SingleOrDefaultAsync(cancellationToken);

        if (after is null)
        {
            return new CloseAlertResult.NotFound(command.AlertId);
        }

        // Closed is final (nothing reopens an alert), and the check constraint guarantees a closed row has its review.
        if (after is not { Status: AlertStatus.Closed, ClosedByOid: { } closedBy, ClosedAt: { } at, Outcome: { } decided })
        {
            throw new InvalidOperationException($"Alert {command.AlertId} matched no open row but is not closed.");
        }

        logger.AlertAlreadyClosed(command.AlertId, command.By.Oid, closedBy);
        return new CloseAlertResult.AlreadyClosed(command.AlertId, closedBy, after.ClosedByName, at, decided);
    }
}
