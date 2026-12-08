using Microsoft.Extensions.Logging.Abstractions;
using TxnWatch.Api.Alerts;
using TxnWatch.Api.Security;
using TxnWatch.Domain.Rules;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// The close command on SQLite: who and when from the caller and the clock, the conditional update, and the answers
/// that are values (not found, already closed). The two-reviewers-at-once race is proven on PostgreSQL in the integration
/// tests; here the rules are.
/// </summary>
public sealed class CloseAlertHandlerTests : IDisposable
{
    private static readonly Reviewer Alice = new(Guid.Parse("f0000000-0000-4000-8000-0000000000a1"), "Alice Fake");
    private static readonly Reviewer Bob = new(Guid.Parse("f0000000-0000-4000-8000-0000000000b2"), "Bob Fake");

    // Seven fractional digits: a µs-precision database must cut the last one, and the 200 must say what is stored.
    private static readonly DateTimeOffset ClockNow = new DateTimeOffset(2026, 12, 7, 11, 30, 0, TimeSpan.Zero).AddTicks(1_234_567);
    private static readonly DateTimeOffset ClockNowMicroseconds = new DateTimeOffset(2026, 12, 7, 11, 30, 0, TimeSpan.Zero).AddTicks(1_234_560);

    private readonly AlertDb alerts = new();
    private readonly TestClock clock = new(ClockNow);

    public void Dispose() => alerts.Dispose();

    private async Task<CloseAlertResult> CloseAsync(Guid alertId, Reviewer by, AlertOutcome? outcome = AlertOutcome.FalsePositive, string? reason = "Known payroll pattern.")
    {
        await using var db = alerts.NewContext();
        var handler = new CloseAlertHandler(db, clock, NullLogger<CloseAlertHandler>.Instance);
        return await handler.HandleAsync(new CloseAlert(alertId, outcome, reason, by), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Close_OfAnOpenAlert_ReturnsClosed_WithTheReviewerAndTheClockToTheMicrosecond()
    {
        var id = await alerts.AddAlertAsync();

        var result = await CloseAsync(id, Alice, AlertOutcome.Escalated);

        var closed = Assert.IsType<CloseAlertResult.Closed>(result);
        Assert.Equal(id, closed.AlertId);
        Assert.Equal(AlertOutcome.Escalated, closed.Outcome);
        Assert.Equal(ClockNowMicroseconds, closed.ClosedAt);
        Assert.Equal(Alice, closed.ClosedBy);
    }

    [Fact]
    public async Task Close_OfAnOpenAlert_StoresEveryReviewField()
    {
        var id = await alerts.AddAlertAsync();

        await CloseAsync(id, Alice, AlertOutcome.FalsePositive, "Known payroll pattern.");

        var row = await alerts.ReadAlertAsync(id);
        Assert.Equal(AlertStatus.Closed, row.Status);
        Assert.Equal(ClockNowMicroseconds, row.ClosedAt);
        Assert.Equal(Alice.Oid, row.ClosedByOid);
        Assert.Equal("Alice Fake", row.ClosedByName);
        Assert.Equal(AlertOutcome.FalsePositive, row.Outcome);
        Assert.Equal("Known payroll pattern.", row.CloseReason);
    }

    [Fact]
    public async Task Close_StoresTheReasonTrimmed()
    {
        var id = await alerts.AddAlertAsync();

        await CloseAsync(id, Alice, reason: "   padded reason text \t\r\n");

        Assert.Equal("padded reason text", (await alerts.ReadAlertAsync(id)).CloseReason);
    }

    [Fact]
    public async Task Close_ByAReviewerWithoutAName_StoresANullName()
    {
        var id = await alerts.AddAlertAsync();

        var result = await CloseAsync(id, new Reviewer(Alice.Oid, null));

        Assert.IsType<CloseAlertResult.Closed>(result);
        Assert.Null((await alerts.ReadAlertAsync(id)).ClosedByName);
    }

    [Fact]
    public async Task Close_OfAnAlertClosedBefore_ReturnsAlreadyClosed_WithTheStoredWhoWhenAndOutcome_AndChangesNothing()
    {
        var firstClosedAt = AlertDb.Base.AddHours(1).AddTicks(10);
        var id = await alerts.AddClosedAlertAsync(Bob.Oid, Bob.Name, firstClosedAt, AlertOutcome.Escalated, "Escalated by Bob first.");

        var result = await CloseAsync(id, Alice, AlertOutcome.FalsePositive, "Alice arrives second.");

        var already = Assert.IsType<CloseAlertResult.AlreadyClosed>(result);
        Assert.Equal(Bob.Oid, already.ClosedByOid);
        Assert.Equal("Bob Fake", already.ClosedByName);
        Assert.Equal(firstClosedAt, already.ClosedAt);
        Assert.Equal(AlertOutcome.Escalated, already.Outcome);

        var row = await alerts.ReadAlertAsync(id);
        Assert.Equal(AlertStatus.Closed, row.Status);
        Assert.Equal(Bob.Oid, row.ClosedByOid);
        Assert.Equal("Bob Fake", row.ClosedByName);
        Assert.Equal(firstClosedAt, row.ClosedAt);
        Assert.Equal(AlertOutcome.Escalated, row.Outcome);
        Assert.Equal("Escalated by Bob first.", row.CloseReason);
    }

    [Fact]
    public async Task Close_Twice_FirstWins_SecondIsAlreadyClosedAsTheFirst()
    {
        var id = await alerts.AddAlertAsync();

        var first = await CloseAsync(id, Alice, AlertOutcome.FalsePositive);
        clock.Advance(TimeSpan.FromMinutes(5));
        var second = await CloseAsync(id, Bob, AlertOutcome.Escalated);

        Assert.IsType<CloseAlertResult.Closed>(first);
        var already = Assert.IsType<CloseAlertResult.AlreadyClosed>(second);
        Assert.Equal(Alice.Oid, already.ClosedByOid);
        Assert.Equal(ClockNowMicroseconds, already.ClosedAt);
        Assert.Equal(AlertOutcome.FalsePositive, already.Outcome);
    }

    [Fact]
    public async Task Close_OfAnUnknownAlert_ReturnsNotFound()
    {
        var unknown = Guid.NewGuid();

        var result = await CloseAsync(unknown, Alice);

        Assert.Equal(new CloseAlertResult.NotFound(unknown), result);
    }

    [Fact]
    public async Task Close_OnlyTouchesTheNamedAlert()
    {
        var target = await alerts.AddAlertAsync(ruleId: "R1");
        var other = await alerts.AddAlertAsync(ruleId: "R2");

        await CloseAsync(target, Alice);

        Assert.Equal(AlertStatus.Open, (await alerts.ReadAlertAsync(other)).Status);
    }

    [Fact]
    public async Task Close_WithoutAnOutcomeOrReason_ThrowsInsteadOfWritingAHalfClosedAlert()
    {
        var id = await alerts.AddAlertAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => CloseAsync(id, Alice, outcome: null));
        await Assert.ThrowsAsync<ArgumentException>(() => CloseAsync(id, Alice, reason: null));

        Assert.Equal(AlertStatus.Open, (await alerts.ReadAlertAsync(id)).Status);
    }
}
