using System.Net;
using System.Text;
using Social.Record;
using Xunit;

namespace Social.Tests;

/// <summary>The API client reads the public API's JSON, here made up in its shape.</summary>
public sealed class RecordApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Canned(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static (RecordApi Api, Canned Handler) Api(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new Canned(_ => (status, body));
        return (new RecordApi(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") }), handler);
    }

    [Fact]
    public async Task Reads_the_votes_ledger()
    {
        var (api, handler) = Api("""
            {"days":[{"date":"2026-12-08","subjects":[
              {"cite":"H.R. 9001","billExternalId":"hr-119-9001","title":"A made-up act","nominationExternalId":null,
               "votes":[{"voteExternalId":"house-119-2-501","chamber":"House","rollNumber":501,"question":"On Passage",
                         "detail":null,"result":"Passed","yea":230,"nay":190,"time":"2026-12-08T19:02:00Z"}]},
              {"cite":"PN 9","billExternalId":null,"title":"A made-up nomination","nominationExternalId":"pn-9","votes":[]}]}],
             "olderCursor":null,"newerCursor":null,"total":1}
            """);

        var ledger = await api.GetVotesAsync(7, Ct);

        Assert.Equal("/api/record/votes?days=7", Assert.Single(handler.Requests));
        var day = Assert.Single(ledger.Days);
        Assert.Equal(new DateOnly(2026, 12, 8), day.Date);
        Assert.Equal("hr-119-9001", day.Subjects[0].BillExternalId);
        Assert.Null(day.Subjects[1].BillExternalId);
        Assert.Equal(
            new LedgerVote("house-119-2-501", "House", "On Passage", "Passed", 230, 190),
            Assert.Single(day.Subjects[0].Votes));
    }

    [Fact]
    public async Task Reads_a_stage_of_the_legislation_list()
    {
        var (api, handler) = Api("""
            {"items":[{"billExternalId":"hr-119-9001","displayId":"H.R. 9001","title":"A made-up act","chamber":"House",
                       "stageKey":"on_floor_origin","statusLabel":"On the floor","latestActionDate":"2026-12-08",
                       "latestActionText":"Placed on the Union Calendar.","sponsor":{"name":"A. Member"}}],
             "total":1,"stageBand":[{"key":"on_floor_origin","label":"On the floor"}]}
            """);

        var page = await api.GetLegislationAsync("on_floor_origin", 100, 100, Ct);

        Assert.Equal(
            "/api/record/legislation?sort=recent-action&stage=on_floor_origin&offset=100&limit=100",
            Assert.Single(handler.Requests));
        Assert.Equal(
            new LegislationItem("hr-119-9001", "H.R. 9001", "A made-up act", "on_floor_origin",
                new DateOnly(2026, 12, 8), "Placed on the Union Calendar."),
            Assert.Single(page.Items));
        Assert.Equal(new StageBand("on_floor_origin", "On the floor"), Assert.Single(page.StageBand!));
    }

    [Fact]
    public async Task Reads_a_bill_with_its_timeline_and_documents()
    {
        var (api, handler) = Api("""
            {"billExternalId":"hr-119-9001","title":"A made-up act","stageKey":"on_floor_other",
             "latestActionDate":"2026-12-08","latestActionText":"Received in the Senate.",
             "timeline":[
               {"kind":"action","date":"2026-12-05","action":{"text":"Passed House.","chamber":"House","actionType":"Floor"},
                "vote":{"voteExternalId":"house-119-2-501","result":"Passed"}},
               {"kind":"amendment-action","date":"2026-12-05","action":{"text":"Amendment agreed to.","chamber":"House"},"vote":null}],
             "documents":[{"group":"bill-text","title":"Engrossed in House","date":"2026-12-05","isLatest":true,"plainVersion":"x"}]}
            """);

        var bill = await api.GetBillAsync("hr-119-9001", Ct);

        Assert.Equal("/api/record/legislation/hr-119-9001", Assert.Single(handler.Requests));
        Assert.NotNull(bill);
        Assert.Equal("on_floor_other", bill.StageKey);
        Assert.Equal("house-119-2-501", bill.Timeline![0].Vote!.VoteExternalId);
        Assert.Null(bill.Timeline[1].Vote);
        Assert.Equal(
            new BillDocument("bill-text", "Engrossed in House", new DateOnly(2026, 12, 5), true),
            Assert.Single(bill.Documents!));
    }

    [Fact]
    public async Task A_bill_the_record_lacks_is_null()
    {
        var (api, _) = Api("""{"title":"Not Found","status":404}""", HttpStatusCode.NotFound);

        Assert.Null(await api.GetBillAsync("hr-119-1", Ct));
    }

    [Fact]
    public async Task Other_failures_are_errors()
    {
        var (api, _) = Api("", HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.GetBillAsync("hr-119-1", Ct));
        await Assert.ThrowsAsync<HttpRequestException>(() => api.GetVotesAsync(7, Ct));
    }

    [Fact]
    public async Task Reads_the_stories_citing_a_bill_or_a_vote()
    {
        var (api, handler) = Api("""
            {"items":[{"slug":"story-a","title":"A made-up story","publishedAt":"2026-12-07T15:00:24+00:00",
                       "cites":[{"label":"H.R. 9001","recordType":"bill","recordRef":"hr-119-9001","code":null}]}],
             "total":1,"offset":0,"limit":100,"hasMore":false}
            """);

        var forBill = await api.GetBillCitingPostsAsync("hr-119-9001", Ct);
        await api.GetVoteCitingPostsAsync("house-119-2-501", Ct);

        Assert.Equal(
            ["/api/record/legislation/hr-119-9001/citing-posts?limit=100", "/api/record/votes/house-119-2-501/citing-posts?limit=100"],
            handler.Requests);
        Assert.Equal(
            new CitingPost("story-a", "A made-up story", new DateTimeOffset(2026, 12, 7, 15, 0, 24, TimeSpan.Zero)),
            Assert.Single(forBill.Items));
    }

    [Fact]
    public async Task Refs_are_escaped_into_the_path()
    {
        var (api, handler) = Api("""{"items":[],"total":0}""");

        await api.GetBillCitingPostsAsync("../x?y", Ct);

        Assert.Equal("/api/record/legislation/..%2Fx%3Fy/citing-posts?limit=100", Assert.Single(handler.Requests));
    }
}
