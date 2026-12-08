using Microsoft.Extensions.Options;
using TxnWatch.Api.Alerts;
using TxnWatch.Domain;
using TxnWatch.Domain.Rules;

namespace TxnWatch.UnitTests.Api;

/// <summary>One alert with its transaction, its review (null while open) and its Splunk link, on SQLite.</summary>
public sealed class GetAlertHandlerTests : IDisposable
{
    private const string TraceId = "0123456789abcdef0123456789abcdef";

    private readonly AlertDb alerts = new();

    public void Dispose() => alerts.Dispose();

    private async Task<AlertDetails?> GetAsync(Guid id, string? splunkWebUrl = "http://127.0.0.1:8000")
    {
        await using var db = alerts.NewContext();
        var options = Options.Create(new AlertsOptions { SplunkWebUrl = splunkWebUrl });
        return await new GetAlertHandler(db, options).HandleAsync(new GetAlert(id), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Get_ReturnsTheAlertAndItsTransaction()
    {
        var id = await alerts.AddAlertAsync(createdAt: AlertDb.Base, traceId: TraceId);

        var details = await GetAsync(id);

        Assert.NotNull(details);
        Assert.Equal(id, details.Id);
        Assert.Equal("R1-STRUCTURING", details.RuleId);
        Assert.Equal("ACC-000001", details.AccountId);
        Assert.Equal("Deposits just under the reporting threshold.", details.Reason);
        Assert.Equal(AlertStatus.Open, details.Status);
        Assert.Equal(AlertDb.Base, details.CreatedAt);
        Assert.Single(details.RelatedTransactionIds);

        var transaction = details.Transaction;
        Assert.Equal(9_500.25m, transaction.Amount);
        Assert.Equal("CAD", transaction.Currency);
        Assert.Equal(TransactionType.CashDeposit, transaction.Type);
        Assert.Equal(Channel.Branch, transaction.Channel);
        Assert.Equal("CA", transaction.CounterpartyCountry);
        Assert.Equal(AlertDb.Base.AddMinutes(-1), transaction.OccurredAt);
        Assert.Equal(2, transaction.Partition);
        Assert.Equal(41, transaction.Offset);
        Assert.Equal(TraceId, details.TraceId);
    }

    [Fact]
    public async Task Get_OfAnOpenAlert_HasNoReview()
    {
        var id = await alerts.AddAlertAsync();

        Assert.Null((await GetAsync(id))!.Review);
    }

    [Fact]
    public async Task Get_AfterAClose_ShowsTheReview()
    {
        var oid = Guid.Parse("f0000000-0000-4000-8000-0000000000a1");
        var closedAt = AlertDb.Base.AddHours(3).AddTicks(120);
        var id = await alerts.AddClosedAlertAsync(oid, "Alice Fake", closedAt, AlertOutcome.Escalated, "Escalated to the case team.");

        var details = await GetAsync(id);

        Assert.Equal(AlertStatus.Closed, details!.Status);
        var review = details.Review;
        Assert.NotNull(review);
        Assert.Equal(AlertOutcome.Escalated, review.Outcome);
        Assert.Equal("Escalated to the case team.", review.Reason);
        Assert.Equal(closedAt, review.ClosedAt);
        Assert.Equal(new ReviewerSummary(oid, "Alice Fake"), review.ClosedBy);
    }

    [Fact]
    public async Task Get_OfAnAlertClosedWithoutAName_HasAReviewWithANullName()
    {
        var id = await alerts.AddClosedAlertAsync(Guid.NewGuid(), null, AlertDb.Base, AlertOutcome.FalsePositive, "Known pattern, no name.");

        Assert.Null((await GetAsync(id))!.Review!.ClosedBy.Name);
    }

    [Fact]
    public async Task Get_OfAnUnknownAlert_IsNull()
    {
        Assert.Null(await GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Get_WithASplunkUrlAndATraceId_HasTheSearchLink()
    {
        var id = await alerts.AddAlertAsync(traceId: TraceId);

        var link = (await GetAsync(id, "http://127.0.0.1:8000"))!.SplunkSearchUrl;

        Assert.NotNull(link);
        Assert.StartsWith("http://127.0.0.1:8000/en-US/app/txnwatch/search?q=", link.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains(TraceId, link.AbsoluteUri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Get_WithoutASplunkWebUrl_HasNoLink(string? splunkWebUrl)
    {
        var id = await alerts.AddAlertAsync(traceId: TraceId);

        Assert.Null((await GetAsync(id, splunkWebUrl))!.SplunkSearchUrl);
    }

    [Fact]
    public async Task Get_WithoutATraceId_HasNoTraceIdAndNoLink()
    {
        // Alerts raised before M3 have no trace id.
        var id = await alerts.AddAlertAsync(traceId: null);

        var details = await GetAsync(id);

        Assert.Null(details!.TraceId);
        Assert.Null(details.SplunkSearchUrl);
    }
}
