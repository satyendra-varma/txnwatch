using TxnWatch.Api.Alerts;
using TxnWatch.Domain.Rules;

namespace TxnWatch.UnitTests.Api;

/// <summary>The reviewer's queue on SQLite: default Open, newest first with an id tie-break, filters, paging.</summary>
public sealed class ListAlertsHandlerTests : IDisposable
{
    private readonly AlertDb alerts = new();

    public void Dispose() => alerts.Dispose();

    private static ListAlerts Query(
        AlertStatusFilter status = AlertStatusFilter.Open, string? rule = null, DateTimeOffset? from = null, DateTimeOffset? to = null, int page = 1, int pageSize = 25) =>
        new(status, rule, from, to, page, pageSize);

    private async Task<AlertPage> ListAsync(ListAlerts query)
    {
        await using var db = alerts.NewContext();
        return await new ListAlertsHandler(db).HandleAsync(query, TestContext.Current.CancellationToken);
    }

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public async Task List_ByDefaultFilter_ReturnsOnlyOpenAlerts()
    {
        var open = await alerts.AddAlertAsync(ruleId: "R1");
        await alerts.AddClosedAlertAsync(Guid.NewGuid(), "Someone Fake", AlertDb.Base, AlertOutcome.FalsePositive, "Closed long ago.", ruleId: "R2");

        var page = await ListAsync(Query());

        Assert.Equal([open], page.Items.Select(a => a.Id));
        Assert.Equal(1, page.TotalCount);
        Assert.All(page.Items, a => Assert.Equal(AlertStatus.Open, a.Status));
    }

    [Theory]
    [InlineData(AlertStatusFilter.Open, 1)]
    [InlineData(AlertStatusFilter.Closed, 1)]
    [InlineData(AlertStatusFilter.All, 2)]
    public async Task List_FiltersByStatus(AlertStatusFilter filter, int expected)
    {
        await alerts.AddAlertAsync(ruleId: "R1");
        await alerts.AddClosedAlertAsync(Guid.NewGuid(), null, AlertDb.Base, AlertOutcome.Escalated, "Escalated for review.", ruleId: "R2");

        var page = await ListAsync(Query(filter));

        Assert.Equal(expected, page.TotalCount);
        Assert.Equal(expected, page.Items.Count);
    }

    [Fact]
    public async Task List_OfAClosedAlert_CarriesItsOutcomeAndClosedAt()
    {
        var closedAt = AlertDb.Base.AddHours(2);
        await alerts.AddClosedAlertAsync(Guid.NewGuid(), null, closedAt, AlertOutcome.Escalated, "Escalated for review.");

        var item = Assert.Single((await ListAsync(Query(AlertStatusFilter.Closed))).Items);

        Assert.Equal(AlertOutcome.Escalated, item.Outcome);
        Assert.Equal(closedAt, item.ClosedAt);
    }

    [Fact]
    public async Task List_IsNewestFirst()
    {
        var oldest = await alerts.AddAlertAsync(createdAt: AlertDb.Base);
        var newest = await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddHours(2));
        var middle = await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddHours(1));

        var page = await ListAsync(Query());

        Assert.Equal([newest, middle, oldest], page.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task List_BreaksTiesOnCreatedAt_ByIdDescending_SoPagesAreStable()
    {
        foreach (var n in new[] { 2, 3, 1 })
        {
            await alerts.AddAlertAsync(id: Id(n), createdAt: AlertDb.Base);
        }

        var all = await ListAsync(Query(pageSize: 10));
        var first = await ListAsync(Query(pageSize: 2, page: 1));
        var second = await ListAsync(Query(pageSize: 2, page: 2));

        Assert.Equal([Id(3), Id(2), Id(1)], all.Items.Select(a => a.Id));
        Assert.Equal([Id(3), Id(2)], first.Items.Select(a => a.Id));
        Assert.Equal([Id(1)], second.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task List_FiltersByRule_Exactly()
    {
        var wanted = await alerts.AddAlertAsync(ruleId: "R2-VELOCITY");
        await alerts.AddAlertAsync(ruleId: "R1-STRUCTURING");
        await alerts.AddAlertAsync(ruleId: "R2-VELOCITY-OTHER");

        var page = await ListAsync(Query(rule: "R2-VELOCITY"));

        Assert.Equal([wanted], page.Items.Select(a => a.Id));
        Assert.Equal(1, page.TotalCount);
    }

    [Fact]
    public async Task List_From_IsInclusive_To_IsExclusive()
    {
        var before = await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddMinutes(-1));
        var atFrom = await alerts.AddAlertAsync(createdAt: AlertDb.Base);
        var inside = await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddMinutes(30));
        var atTo = await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddHours(1));

        var page = await ListAsync(Query(from: AlertDb.Base, to: AlertDb.Base.AddHours(1)));

        Assert.Equal([inside, atFrom], page.Items.Select(a => a.Id));
        Assert.DoesNotContain(before, page.Items.Select(a => a.Id));
        Assert.DoesNotContain(atTo, page.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task List_From_WithAnotherOffset_ComparesByInstant()
    {
        var at = await alerts.AddAlertAsync(createdAt: AlertDb.Base);

        // 05:00 at -05:00 is 10:00 UTC, the alert's instant: included by an inclusive from.
        var page = await ListAsync(Query(from: new DateTimeOffset(2026, 12, 7, 5, 0, 0, TimeSpan.FromHours(-5))));

        Assert.Equal([at], page.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task List_Paging_ReturnsTheRequestedPage_AndTheTotalOfAllPages()
    {
        for (var i = 0; i < 5; i++)
        {
            await alerts.AddAlertAsync(createdAt: AlertDb.Base.AddMinutes(i));
        }

        var page2 = await ListAsync(Query(page: 2, pageSize: 2));
        var page3 = await ListAsync(Query(page: 3, pageSize: 2));
        var beyond = await ListAsync(Query(page: 4, pageSize: 2));

        Assert.Equal(2, page2.Items.Count);
        Assert.Single(page3.Items);
        Assert.Empty(beyond.Items);
        Assert.All(new[] { page2, page3, beyond }, p => Assert.Equal(5, p.TotalCount));
        Assert.Equal((2, 2), (page2.Page, page2.PageSize));
        Assert.Equal(
            [AlertDb.Base.AddMinutes(2), AlertDb.Base.AddMinutes(1)],
            page2.Items.Select(a => a.CreatedAt));
    }

    [Fact]
    public async Task List_OfNothing_IsAnEmptyPage()
    {
        var page = await ListAsync(Query());

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
    }

    [Fact]
    public async Task List_ReturnsTheSummaryFields()
    {
        var id = await alerts.AddAlertAsync(createdAt: AlertDb.Base);

        var item = Assert.Single((await ListAsync(Query())).Items);

        Assert.Equal(id, item.Id);
        Assert.Equal("R1-STRUCTURING", item.RuleId);
        Assert.Equal("ACC-000001", item.AccountId);
        Assert.Equal(AlertStatus.Open, item.Status);
        Assert.Equal(AlertDb.Base, item.CreatedAt);
        Assert.Null(item.Outcome);
        Assert.Null(item.ClosedAt);
    }
}
