using System.Net;
using System.Text;
using Social.Members;
using Xunit;

namespace Social.Tests;

/// <summary>The client for the site API's member accounts endpoints, over made-up answers.</summary>
public sealed class MemberSocialsApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Account = """
        {"id":"a7f3","platform":"bluesky","address":"https://bsky.app/profile/madeup.example.test","handle":"madeup.example.test",
         "kind":"official","canShow":true,"note":"A made-up note.","added":"2026-12-09T17:00:00Z","changed":"2026-12-10T08:30:00Z"}
        """;

    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(string Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method.Method, request.RequestUri!.PathAndQuery,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static (MemberSocialsApi Api, Canned Handler) Api(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new Canned(status, body);
        return (new MemberSocialsApi(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") }), handler);
    }

    [Fact]
    public async Task A_read_asks_only_for_what_was_given()
    {
        var (api, handler) = Api($$"""
            {"sitting":2,"total":1,"next":"c2","members":[{"code":"us","memberId":"A000001","name":"Ada Madeup","chamber":"Senate",
             "district":null,"website":"https://example.test/ada","current":true,"accounts":[{{Account}}]}]}
            """);

        var page = await api.ReadAsync(
            new MemberSocialsQuery("us", ["A000001", "B000002"], Platform: "bluesky", Kind: "official", CanShow: false, Cursor: "c1"), Ct);

        Assert.Equal(
            ("GET", "/api/members/socials?code=us&member=A000001&member=B000002&platform=bluesky&kind=official&canShow=false&cursor=c1"),
            (Assert.Single(handler.Requests).Method, handler.Requests[0].Path));
        Assert.Equal((2, 1, "c2"), (page.Sitting, page.Total, page.Next));
        var member = Assert.Single(page.Members);
        Assert.Equal(("Ada Madeup", true, null), (member.Name, member.Current, member.District));
        var account = Assert.Single(member.Accounts);
        Assert.Equal(("a7f3", "bluesky", "madeup.example.test", true), (account.Id, account.Platform, account.Handle, account.CanShow));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 8, 30, 0, TimeSpan.Zero), account.Changed);
    }

    [Fact]
    public async Task A_read_by_name_address_or_for_the_missing_escapes_what_it_sends()
    {
        var (api, handler) = Api("""{"sitting":null,"total":0,"next":null,"members":[]}""");

        await api.ReadAsync(new MemberSocialsQuery(Name: "Ada Madeup"), Ct);
        await api.ReadAsync(new MemberSocialsQuery(Address: "https://x.com/SenMadeup"), Ct);
        await api.ReadAsync(new MemberSocialsQuery("wa", Missing: true, Limit: 200), Ct);

        Assert.Equal(
            [
                "/api/members/socials?name=Ada%20Madeup",
                "/api/members/socials?address=https%3A%2F%2Fx.com%2FSenMadeup",
                "/api/members/socials?code=wa&missing=true&limit=200",
            ],
            handler.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task Adding_sends_the_list_and_reads_an_answer_for_each()
    {
        var (api, handler) = Api($$"""
            {"results":[
              {"status":"added","member":{"code":"us","memberId":"A000001","name":"Ada Madeup"},"account":{{Account}},"problem":null},
              {"status":"held","member":{"code":"us","memberId":"A000001","name":"Ada Madeup"},"account":{{Account}},
               "notApplied":["kind","note"],"problem":null},
              {"status":"refused","member":null,"account":null,
               "problem":{"type":"https://example.test/problems/member_not_found","title":"There is no such member.","status":404,"code":"member_not_found","field":null} }]}
            """);

        var outcomes = await api.AddAsync(
            [
                new NewMemberSocial("us", "A000001", "https://bsky.app/profile/madeup.example.test", "official", true, "A made-up note."),
                new NewMemberSocial("us", "Z999999", "https://x.com/Nobody", "campaign", false, null),
            ], Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("POST", "/api/members/socials"), (request.Method, request.Path));
        Assert.Equal(
            """{"accounts":[{"code":"us","memberId":"A000001","address":"https://bsky.app/profile/madeup.example.test","kind":"official","canShow":true,"note":"A made-up note."},{"code":"us","memberId":"Z999999","address":"https://x.com/Nobody","kind":"campaign","canShow":false}]}""",
            request.Body);
        Assert.Equal(["added", "held", "refused"], outcomes.Select(o => o.Status));
        Assert.Equal(["kind", "note"], outcomes[1].NotApplied);
        Assert.Null(outcomes[0].NotApplied);
        Assert.Equal("Ada Madeup", outcomes[0].Member?.Name);
        Assert.Equal("a7f3", outcomes[0].Account?.Id);
        Assert.Equal(
            new MemberSocialRefusal("member_not_found", "There is no such member."),
            MemberSocialRefusal.From(outcomes[2].Problem!));
    }

    [Fact]
    public async Task A_change_sends_only_what_changes_and_keeps_an_empty_note()
    {
        var (api, handler) = Api("""{"results":[]}""");

        await api.UpdateAsync(
            [new MemberSocialChange("a7f3", CanShow: false, Note: ""), new MemberSocialChange("b8e4", Kind: "personal")], Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("PATCH", "/api/members/socials"), (request.Method, request.Path));
        Assert.Equal(
            """{"changes":[{"id":"a7f3","canShow":false,"note":""},{"id":"b8e4","kind":"personal"}]}""", request.Body);
    }

    [Fact]
    public async Task Removing_sends_the_ids()
    {
        var (api, handler) = Api("""{"results":[]}""");

        await api.RemoveAsync(["a7f3", "b8e4"], Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("POST", "/api/members/socials/remove", """{"ids":["a7f3","b8e4"]}"""), request);
    }

    [Fact]
    public async Task A_refused_request_is_the_APIs_problem_with_its_code()
    {
        var (api, _) = Api(
            """{"type":"https://example.test/problems/invalid_request","title":"Too many items.","status":400,"code":"invalid_request","field":"accounts"}""",
            HttpStatusCode.BadRequest);

        var problem = await Assert.ThrowsAsync<MemberSocialsProblem>(() => api.RemoveAsync(["a7f3"], Ct));

        Assert.Equal(new MemberSocialRefusal("invalid_request", "Too many items.", "accounts"), problem.Refusal);
    }

    [Fact]
    public async Task What_isnt_a_problem_is_told_apart_by_its_status()
    {
        var read = new MemberSocialsQuery("us");

        await Assert.ThrowsAsync<MemberSocialsAccessException>(() => Api("", HttpStatusCode.Forbidden).Api.ReadAsync(read, Ct));
        await Assert.ThrowsAsync<MemberSocialsNotThereException>(() => Api("", HttpStatusCode.NotFound).Api.ReadAsync(read, Ct));
        await Assert.ThrowsAsync<HttpRequestException>(() => Api("<html>", HttpStatusCode.BadGateway).Api.ReadAsync(read, Ct));
    }
}
