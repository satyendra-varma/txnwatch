using System.Net;
using System.Text.Json;
using TxnWatch.Domain.Rules;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>GET /alerts and GET /alerts/{id} against PostgreSQL: the queue, its filters and paging, one alert's details, and the 400s and 404s.</summary>
[Trait("Category", "Integration")]
public sealed class AlertsReadTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static string Reader() => FakeToken.Reader().Build();

    private async Task<JsonElement> ListAsync(string query = "")
    {
        using var client = Factory.CreateClient();
        var response = await GetAsync(client, "/alerts" + query, Reader());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static Guid[] Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];

    private Task<Guid> SeedClosedAsync(DateTimeOffset createdAt, string ruleId = "R1-STRUCTURING") =>
        Db.SeedAlertAsync(createdAt, ruleId, configure: a =>
        {
            a.Status = AlertStatus.Closed;
            a.ClosedAt = createdAt.AddHours(1);
            a.ClosedByOid = Guid.Parse("f0000000-0000-4000-8000-0000000000a1");
            a.ClosedByName = "Alice Fake";
            a.Outcome = AlertOutcome.Escalated;
            a.CloseReason = "Escalated to the case team.";
        });

    [Fact]
    public async Task List_ByDefault_ReturnsTheOpenAlerts_NewestFirst_WithThePageEnvelope()
    {
        var oldest = await Db.SeedAlertAsync(T0, "R1");
        var newest = await Db.SeedAlertAsync(T0.AddHours(2), "R2");
        var middle = await Db.SeedAlertAsync(T0.AddHours(1), "R3");
        await SeedClosedAsync(T0.AddHours(3), "R4");

        var page = await ListAsync();

        Assert.Equal([newest, middle, oldest], Ids(page));
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(25, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task List_ReturnsCamelCaseSummaries_WithEnumsAsNames()
    {
        var id = await Db.SeedAlertAsync(T0, "R1-STRUCTURING");

        var item = (await ListAsync()).GetProperty("items")[0];

        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal("R1-STRUCTURING", item.GetProperty("ruleId").GetString());
        Assert.Equal("ACC-000001", item.GetProperty("accountId").GetString());
        Assert.Equal("Open", item.GetProperty("status").GetString());
        Assert.Equal(T0, item.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("outcome").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("closedAt").ValueKind);
    }

    [Theory]
    [InlineData("status=Open", 2)]
    [InlineData("status=Closed", 1)]
    [InlineData("status=All", 3)]
    public async Task List_FiltersByStatus(string query, int expected)
    {
        await Db.SeedAlertAsync(T0, "R1");
        await Db.SeedAlertAsync(T0.AddHours(1), "R2");
        await SeedClosedAsync(T0.AddHours(2), "R3");

        var page = await ListAsync("?" + query);

        Assert.Equal(expected, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task List_OfClosedAlerts_ShowsTheirOutcomeAndClosedAt()
    {
        await SeedClosedAsync(T0);

        var item = (await ListAsync("?status=Closed")).GetProperty("items")[0];

        Assert.Equal("Closed", item.GetProperty("status").GetString());
        Assert.Equal("Escalated", item.GetProperty("outcome").GetString());
        Assert.Equal(T0.AddHours(1), item.GetProperty("closedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task List_FiltersByRule()
    {
        var wanted = await Db.SeedAlertAsync(T0, "R2-VELOCITY");
        await Db.SeedAlertAsync(T0.AddMinutes(1), "R1-STRUCTURING");

        Assert.Equal([wanted], Ids(await ListAsync("?rule=R2-VELOCITY")));
    }

    [Fact]
    public async Task List_FromIsInclusive_ToIsExclusive_OnCreatedAt()
    {
        await Db.SeedAlertAsync(T0.AddMinutes(-1), "R0");
        var atFrom = await Db.SeedAlertAsync(T0, "R1");
        var inside = await Db.SeedAlertAsync(T0.AddMinutes(30), "R2");
        await Db.SeedAlertAsync(T0.AddHours(1), "R3");

        var page = await ListAsync("?from=2026-12-01T10:00:00Z&to=2026-12-01T11:00:00Z");

        Assert.Equal([inside, atFrom], Ids(page));
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task List_FromWithAnotherOffset_ComparesByInstant()
    {
        var at = await Db.SeedAlertAsync(T0, "R1");

        // 05:00 at -05:00 is 10:00 UTC. The offset's "+" would need escaping, so the test uses a minus.
        var page = await ListAsync("?from=2026-12-01T05:00:00-05:00");

        Assert.Equal([at], Ids(page));
    }

    [Fact]
    public async Task List_Pages_AndTheTotalCountCoversAllPages()
    {
        for (var i = 0; i < 5; i++)
        {
            await Db.SeedAlertAsync(T0.AddMinutes(i), $"R{i}");
        }

        var second = await ListAsync("?page=2&pageSize=2");
        var third = await ListAsync("?page=3&pageSize=2");

        Assert.Equal(2, second.GetProperty("items").GetArrayLength());
        Assert.Equal(1, third.GetProperty("items").GetArrayLength());
        Assert.Equal(5, third.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, second.GetProperty("page").GetInt32());
        Assert.Equal(2, second.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task List_AtTheMaximumPageSize_IsAccepted() =>
        Assert.Equal(100, (await ListAsync("?pageSize=100")).GetProperty("pageSize").GetInt32());

    [Theory]
    [InlineData("pageSize=1000", "pageSize")]
    [InlineData("pageSize=101", "pageSize")]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=-1", "pageSize")]
    [InlineData("page=0", "page")]
    [InlineData("page=10001", "page")]
    [InlineData("status=7", "status")]
    [InlineData("rule=", "rule")]
    [InlineData("rule=%20%20", "rule")]
    [InlineData("from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z", "to")]
    [InlineData("from=2026-12-01T00:00:00Z&to=2026-12-01T00:00:00Z", "to")]
    public async Task List_WithAnInvalidQuery_Is400_NamingTheField(string query, string field)
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts?" + query, Reader());

        Assert.Equal([field], await ErrorFieldsAsync(response));
    }

    [Theory]
    [InlineData("status=Foo", "status")]
    [InlineData("pageSize=abc", "pageSize")]
    [InlineData("page=1.5", "page")]
    [InlineData("from=yesterday", "from")]
    [InlineData("to=not-a-date", "to")]
    public async Task List_WithAValueThatDoesNotBind_Is400_NamingTheParameter(string query, string field)
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts?" + query, Reader());

        Assert.Equal([field], await ErrorFieldsAsync(response));
    }

    [Fact]
    public async Task List_WithSeveralMistakes_ReportsEveryField()
    {
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, "/alerts?page=0&pageSize=1000&rule=", Reader());

        Assert.Equal(["page", "pageSize", "rule"], await ErrorFieldsAsync(response));
    }

    [Fact]
    public async Task Get_ReturnsTheAlert_ItsTransaction_TheTraceId_AndTheSplunkLink()
    {
        var id = await Db.SeedAlertAsync(T0, "R1-STRUCTURING", traceId: "0123456789abcdef0123456789abcdef");
        using var client = Factory.CreateClient();

        var response = await GetAsync(client, $"/alerts/{id}", Reader());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var alert = await ReadJsonAsync(response);
        Assert.Equal(id, alert.GetProperty("id").GetGuid());
        Assert.Equal("R1-STRUCTURING", alert.GetProperty("ruleId").GetString());
        Assert.Equal("Open", alert.GetProperty("status").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef", alert.GetProperty("traceId").GetString());
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("review").ValueKind);
        Assert.Equal(1, alert.GetProperty("relatedTransactionIds").GetArrayLength());

        var link = alert.GetProperty("splunkSearchUrl").GetString();
        Assert.StartsWith($"{ApiFactory.SplunkWebUrl}/en-US/app/txnwatch/search?q=", link, StringComparison.Ordinal);
        Assert.Contains("0123456789abcdef0123456789abcdef", link, StringComparison.Ordinal);
        Assert.EndsWith("&earliest=-14d&latest=now", link, StringComparison.Ordinal);

        var transaction = alert.GetProperty("transaction");
        Assert.Equal(9500.25m, transaction.GetProperty("amount").GetDecimal());
        Assert.Equal("CAD", transaction.GetProperty("currency").GetString());
        Assert.Equal("CashDeposit", transaction.GetProperty("type").GetString());
        Assert.Equal("Branch", transaction.GetProperty("channel").GetString());
        Assert.Equal("CA", transaction.GetProperty("counterpartyCountry").GetString());
        Assert.Equal(2, transaction.GetProperty("partition").GetInt32());
        Assert.Equal(41, transaction.GetProperty("offset").GetInt64());
    }

    [Fact]
    public async Task Get_OfAnAlertWithoutATraceId_HasNoTraceIdAndNoLink()
    {
        var id = await Db.SeedAlertAsync(T0, traceId: null);
        using var client = Factory.CreateClient();

        var alert = await ReadJsonAsync(await GetAsync(client, $"/alerts/{id}", Reader()));

        Assert.Equal(JsonValueKind.Null, alert.GetProperty("traceId").ValueKind);
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("splunkSearchUrl").ValueKind);
    }

    [Fact]
    public async Task Get_OfAClosedAlert_ShowsTheReview()
    {
        var id = await SeedClosedAsync(T0);
        using var client = Factory.CreateClient();

        var review = (await ReadJsonAsync(await GetAsync(client, $"/alerts/{id}", Reader()))).GetProperty("review");

        Assert.Equal("Escalated", review.GetProperty("outcome").GetString());
        Assert.Equal("Escalated to the case team.", review.GetProperty("reason").GetString());
        Assert.Equal(T0.AddHours(1), review.GetProperty("closedAt").GetDateTimeOffset());
        Assert.Equal("Alice Fake", review.GetProperty("closedBy").GetProperty("name").GetString());
        Assert.Equal(Guid.Parse("f0000000-0000-4000-8000-0000000000a1"), review.GetProperty("closedBy").GetProperty("oid").GetGuid());
    }

    [Fact]
    public async Task Get_OfAnUnknownAlert_Is404()
    {
        using var client = Factory.CreateClient();

        await AssertProblemAsync(await GetAsync(client, $"/alerts/{Guid.NewGuid()}", Reader()), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_WithAnIdThatIsNotAGuid_Is404()
    {
        using var client = Factory.CreateClient();

        await AssertProblemAsync(await GetAsync(client, "/alerts/not-a-guid", Reader()), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task APostToTheList_Is405()
    {
        using var client = Factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Post, "/alerts", Reader(), "{}");

        await AssertProblemAsync(response, HttpStatusCode.MethodNotAllowed);
    }
}
