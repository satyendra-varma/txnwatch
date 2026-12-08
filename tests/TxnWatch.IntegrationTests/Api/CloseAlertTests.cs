using System.Net;
using System.Text.Json;
using TxnWatch.Domain.Rules;
using TxnWatch.Persistence;
using Xunit;

namespace TxnWatch.IntegrationTests.Api;

/// <summary>
/// POST /alerts/{id}/close against PostgreSQL: the 200 and what it stores, the 409 for the second reviewer, 404, every 400,
/// and the race (two reviewers at the same moment: exactly one wins).
/// </summary>
[Trait("Category", "Integration")]
public sealed class CloseAlertTests(ApiFixture fixture) : ApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private const string Reason = "Known payroll pattern for this employer.";

    private static string CloseBody(string outcome = "FalsePositive", string reason = Reason) =>
        JsonSerializer.Serialize(new { outcome, reason });

    [Fact]
    public async Task Close_ByAReviewer_Is200_AndTheRowHasEveryReviewField()
    {
        var id = await Db.SeedAlertAsync();
        var oid = Guid.NewGuid();
        using var client = Factory.CreateClient();
        var before = DateTimeOffset.UtcNow;

        var response = await CloseAsync(client, id, FakeToken.Reviewer(oid.ToString(), "Alice Fake").Build(), CloseBody("Escalated", $"   {Reason}  "));
        var after = DateTimeOffset.UtcNow;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadJsonAsync(response);
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal("Closed", body.GetProperty("status").GetString());
        Assert.Equal("Escalated", body.GetProperty("outcome").GetString());
        Assert.Equal(oid, body.GetProperty("closedBy").GetProperty("oid").GetGuid());
        Assert.Equal("Alice Fake", body.GetProperty("closedBy").GetProperty("name").GetString());

        var row = await Db.ReadAlertAsync(id);
        Assert.Equal(AlertStatus.Closed, row.Status);
        Assert.Equal(oid, row.ClosedByOid);
        Assert.Equal("Alice Fake", row.ClosedByName);
        Assert.Equal(AlertOutcome.Escalated, row.Outcome);
        Assert.Equal(Reason, row.CloseReason); // trimmed

        // When: from the server's clock, inside the request window, and the response says exactly what is stored.
        Assert.NotNull(row.ClosedAt);
        Assert.InRange(row.ClosedAt.Value, PostgresPrecision.ToMicroseconds(before), after);
        Assert.Equal(row.ClosedAt, body.GetProperty("closedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Close_ByAReviewerWithoutANameClaim_StoresANullName_AndStillCloses()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer(name: null).Build());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null((await Db.ReadAlertAsync(id)).ClosedByName);
        Assert.Equal(JsonValueKind.Null, (await ReadJsonAsync(response)).GetProperty("closedBy").GetProperty("name").ValueKind);
    }

    [Fact]
    public async Task Close_OnlyTouchesTheNamedAlert()
    {
        var target = await Db.SeedAlertAsync(ruleId: "R1");
        var other = await Db.SeedAlertAsync(ruleId: "R2");
        using var client = Factory.CreateClient();

        await CloseAsync(client, target, FakeToken.Reviewer().Build());

        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(other)).Status);
    }

    [Fact]
    public async Task AClosedAlert_LeavesTheOpenQueue_AndShowsInTheClosedOne()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer().Build();
        await CloseAsync(client, id, token);

        var open = await ReadJsonAsync(await GetAsync(client, "/alerts", token));
        var closed = await ReadJsonAsync(await GetAsync(client, "/alerts?status=Closed", token));
        var details = await ReadJsonAsync(await GetAsync(client, $"/alerts/{id}", token));

        Assert.Equal(0, open.GetProperty("totalCount").GetInt32());
        Assert.Equal(id, closed.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(Reason, details.GetProperty("review").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Close_Twice_TheSecondIs409_NamingWhoClosedItAndWhen_AndChangesNothing()
    {
        var id = await Db.SeedAlertAsync();
        var firstOid = Guid.NewGuid();
        using var client = Factory.CreateClient();
        var first = await CloseAsync(client, id, FakeToken.Reviewer(firstOid.ToString(), "Alice Fake").Build(), CloseBody("Escalated", "Escalated by Alice first."));
        var firstBody = await ReadJsonAsync(first);
        var stored = await Db.ReadAlertAsync(id);

        var second = await CloseAsync(client, id, FakeToken.Reviewer(Guid.NewGuid().ToString(), "Bob Fake").Build(), CloseBody("FalsePositive", "Bob arrives second, too late."));

        var problem = await AssertProblemAsync(second, HttpStatusCode.Conflict);
        Assert.Equal("Alert already closed", problem.GetProperty("title").GetString());
        var closedBy = problem.GetProperty("closedBy");
        Assert.Equal(firstOid, closedBy.GetProperty("oid").GetGuid());
        Assert.Equal("Alice Fake", closedBy.GetProperty("name").GetString());
        Assert.Equal(firstBody.GetProperty("closedAt").GetDateTimeOffset(), problem.GetProperty("closedAt").GetDateTimeOffset());
        Assert.Equal("Escalated", problem.GetProperty("outcome").GetString());

        var after = await Db.ReadAlertAsync(id);
        Assert.Equal(stored.ClosedByOid, after.ClosedByOid);
        Assert.Equal(stored.ClosedAt, after.ClosedAt);
        Assert.Equal(AlertOutcome.Escalated, after.Outcome);
        Assert.Equal("Escalated by Alice first.", after.CloseReason);
    }

    [Fact]
    public async Task Close_TheSameReviewerTwice_IsAlso409()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer().Build();

        await CloseAsync(client, id, token);

        await AssertProblemAsync(await CloseAsync(client, id, token), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Close_OfAnUnknownAlert_Is404()
    {
        using var client = Factory.CreateClient();

        await AssertProblemAsync(await CloseAsync(client, Guid.NewGuid(), FakeToken.Reviewer().Build()), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Close_WithAnIdThatIsNotAGuid_Is404()
    {
        using var client = Factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Post, "/alerts/not-a-guid/close", FakeToken.Reviewer().Build(), ValidCloseBody);

        await AssertProblemAsync(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Close_WithoutAReasonOrAnOutcome_Is400_ListingBothFields()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), "{}");

        Assert.Equal(["outcome", "reason"], await ErrorFieldsAsync(response));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("""{"outcome":"FalsePositive"}""", "reason")]
    [InlineData("""{"reason":"Known payroll pattern for this employer."}""", "outcome")]
    [InlineData("""{"outcome":null,"reason":"Known payroll pattern for this employer."}""", "outcome")]
    [InlineData("""{"outcome":"Escalated","reason":null}""", "reason")]
    [InlineData("""{"outcome":"Escalated","reason":""}""", "reason")]
    [InlineData("""{"outcome":"Escalated","reason":"          "}""", "reason")]
    [InlineData("""{"outcome":"Escalated","reason":"too short"}""", "reason")]
    [InlineData("""{"outcome":"Escalated","reason":"  nine char  "}""", "reason")]
    public async Task Close_WithAnInvalidField_Is400_NamingIt(string body, string field)
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), body);

        Assert.Equal([field], await ErrorFieldsAsync(response));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Fact]
    public async Task Close_WithAReasonOfTenAndOfThousandCharacters_Is200()
    {
        using var client = Factory.CreateClient();
        var token = FakeToken.Reviewer().Build();

        foreach (var length in new[] { 10, 1000 })
        {
            var id = await Db.SeedAlertAsync();
            var response = await CloseAsync(client, id, token, CloseBody(reason: new string('x', length)));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(length, (await Db.ReadAlertAsync(id)).CloseReason!.Length);
        }
    }

    [Fact]
    public async Task Close_WithAReasonOfOneThousandAndOneCharacters_Is400()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), CloseBody(reason: new string('x', 1001)));

        Assert.Equal(["reason"], await ErrorFieldsAsync(response));
    }

    [Theory]
    [InlineData("""{"outcome":"FalsePositive","reason":"Known payroll pattern for this employer.","closedBy":"someone"}""", "closedBy")]
    [InlineData("""{"outcome":"FalsePositive","reason":"Known payroll pattern for this employer.","closedAt":"2020-01-01T00:00:00Z"}""", "closedAt")]
    [InlineData("""{"outcome":"FalsePositive","reason":"Known payroll pattern for this employer.","status":"Closed"}""", "status")]
    public async Task Close_WithAMemberThatIsNotPartOfTheRequest_Is400_NamingIt_AndSetsNothing(string body, string field)
    {
        // Who and when come from the token and the clock: a body that tries to set them is refused, not ignored.
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), body);

        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest);
        Assert.Equal([field], problem.GetProperty("errors").EnumerateObject().Select(p => p.Name));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("""{"outcome":1,"reason":"Known payroll pattern for this employer."}""", "outcome")]
    [InlineData("""{"outcome":"Maybe","reason":"Known payroll pattern for this employer."}""", "outcome")]
    [InlineData("""{"outcome":"FalsePositive","reason":12345678901}""", "reason")]
    [InlineData("""{"outcome":["FalsePositive"],"reason":"Known payroll pattern for this employer."}""", "outcome")]
    public async Task Close_WithAValueOfTheWrongType_Is400_NamingTheField(string body, string field)
    {
        // An enum as a number would silently mean "whatever 1 is today": names only.
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), body);

        Assert.Equal([field], await ErrorFieldsAsync(response));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    public async Task Close_WithAMalformedOrEmptyBody_Is400_AboutTheBody(string body)
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), body);

        Assert.Equal(["body"], await ErrorFieldsAsync(response));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Fact]
    public async Task Close_WithTruncatedJson_Is400_AProblemBody()
    {
        // The parser's error path names the last member it was reading ("reason"), not "body": any 400 will do here.
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), """{"outcome":"FalsePositive","reason":""");

        Assert.Single(await ErrorFieldsAsync(response));
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Fact]
    public async Task Close_WithNoBodyAtAll_Is400()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();

        var response = await SendAsync(client, HttpMethod.Post, $"/alerts/{id}/close", FakeToken.Reviewer().Build());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Close_WithAWrongContentType_Is415()
    {
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        using var request = Request(HttpMethod.Post, $"/alerts/{id}/close", FakeToken.Reviewer().Build());
        request.Content = new StringContent(ValidCloseBody, System.Text.Encoding.UTF8, "text/plain");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.UnsupportedMediaType);
        Assert.Equal(AlertStatus.Open, (await Db.ReadAlertAsync(id)).Status);
    }

    [Fact]
    public async Task Close_WithAnAlreadyClosedAlertAndAnInvalidBody_Is400_BeforeTheHandlerLooks()
    {
        // Validation is the decorator in front of the handler: an invalid request never reaches the database.
        var id = await Db.SeedAlertAsync();
        using var client = Factory.CreateClient();
        await CloseAsync(client, id, FakeToken.Reviewer().Build());

        var response = await CloseAsync(client, id, FakeToken.Reviewer().Build(), "{}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TwentyPairsOfReviewersClosingAtTheSameMoment_EachPairHasExactlyOneWinner()
    {
        const int pairs = 20;
        using var alice = Factory.CreateClient();
        using var bob = Factory.CreateClient();
        var aliceOid = Guid.NewGuid();
        var bobOid = Guid.NewGuid();
        var aliceToken = FakeToken.Reviewer(aliceOid.ToString(), "Alice Fake").Build();
        var bobToken = FakeToken.Reviewer(bobOid.ToString(), "Bob Fake").Build();

        // Warm up (JIT, connection pool, token validation) so the pairs really overlap.
        await GetAsync(alice, "/alerts", aliceToken);
        await GetAsync(bob, "/alerts", bobToken);

        var ct = TestContext.Current.CancellationToken;
        var aliceWins = 0;
        var bobWins = 0;
        for (var pair = 0; pair < pairs; pair++)
        {
            var id = await Db.SeedAlertAsync(ruleId: $"R{pair}");
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<HttpResponseMessage> RaceAsync(HttpClient client, string token, string outcome)
            {
                await gate.Task;
                return await CloseAsync(client, id, token, CloseBody(outcome, $"Closed by the racing reviewer, pair {pair}."));
            }

            var a = Task.Run(() => RaceAsync(alice, aliceToken, "FalsePositive"), ct);
            var b = Task.Run(() => RaceAsync(bob, bobToken, "Escalated"), ct);
            gate.SetResult();
            var responses = await Task.WhenAll(a, b);

            var statuses = responses.Select(r => r.StatusCode).Order().ToArray();
            Assert.True(
                statuses is [HttpStatusCode.OK, HttpStatusCode.Conflict],
                $"Pair {pair}: expected one 200 and one 409, got {string.Join(", ", statuses)}.");

            var aliceWon = responses[0].StatusCode == HttpStatusCode.OK;
            var winnerOid = aliceWon ? aliceOid : bobOid;
            var row = await Db.ReadAlertAsync(id);
            Assert.Equal(AlertStatus.Closed, row.Status);
            Assert.Equal(winnerOid, row.ClosedByOid);
            Assert.Equal(aliceWon ? AlertOutcome.FalsePositive : AlertOutcome.Escalated, row.Outcome);

            // The loser is told who won, and it is the one the row holds.
            var loser = await ReadJsonAsync(responses[aliceWon ? 1 : 0]);
            Assert.Equal(winnerOid, loser.GetProperty("closedBy").GetProperty("oid").GetGuid());

            if (aliceWon)
            {
                aliceWins++;
            }
            else
            {
                bobWins++;
            }
        }

        Assert.Equal(pairs, aliceWins + bobWins);
    }

    [Fact]
    public async Task ManyReviewersClosingTheSameAlertTogether_ExactlyOneWins()
    {
        const int reviewers = 12;
        var id = await Db.SeedAlertAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var people = Enumerable.Range(0, reviewers).Select(_ => Guid.NewGuid()).ToArray();
        var clients = people.Select(_ => Factory.CreateClient()).ToArray();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var tasks = people.Select((oid, i) => Task.Run(async () =>
            {
                var token = FakeToken.Reviewer(oid.ToString(), $"Reviewer {i}").Build();
                await gate.Task;
                return (Oid: oid, Response: await CloseAsync(clients[i], id, token));
            }, ct)).ToArray();
            gate.SetResult();
            var results = await Task.WhenAll(tasks);

            var winners = results.Where(r => r.Response.StatusCode == HttpStatusCode.OK).ToList();
            Assert.Single(winners);
            Assert.Equal(reviewers - 1, results.Count(r => r.Response.StatusCode == HttpStatusCode.Conflict));
            Assert.Equal(winners[0].Oid, (await Db.ReadAlertAsync(id)).ClosedByOid);
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }
}
