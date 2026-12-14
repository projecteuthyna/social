using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>
/// What the Social Desk's pages ask the service for, over stand-ins for
/// Bluesky and the embedding model. Every account and post is made up.
/// </summary>
public sealed class DeskTests : IClassFixture<McpEndpointTests.Factory>, IDisposable
{
    private const string Vote = "Senators and representatives cast votes on bills after hearings in committees";
    private const string Match = "The teams played two games and the players kept the scores close";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly McpEndpointTests.Factory shared;
    private readonly WebApplicationFactory<Program> factory;

    public DeskTests(McpEndpointTests.Factory shared)
    {
        this.shared = shared;
        shared.World.Handles["rep.example.com"] = Events.Rep;
        shared.World.Handles["reporter.example.com"] = Events.Reporter;
        // Each test gets its own copy of the service, so its own follow list, feed and marks.
        factory = shared.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmbedder, WordsEmbedder>()));
    }

    public void Dispose() => factory.Dispose();

    private HttpClient Client(string? roles = "Social.Read,Social.Posts.Write")
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (roles is not null)
        {
            http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        }
        return http;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private async Task<JsonNode> Feed(string query = "") => await Json(await Client().GetAsync($"/desk/api/feed{query}", Ct));

    private static string[] Posts(JsonNode feed) => [.. feed["posts"]!.AsArray().Select(p => p!["post"]!.GetValue<string>())];

    private async Task<JsonNode> Mark(string post, string mark) =>
        await Json(await Client().PostAsJsonAsync("/desk/api/marks", new { post, mark }, Ct));

    private async Task Follow(string did, string? kind = null) =>
        await Json(await Client().PutAsJsonAsync("/desk/api/follows", new { did, kind }, Ct));

    /// <summary>A made-up post, on Bluesky and heard from the stream, then scored.</summary>
    private async Task<string> Posted(string handle, string did, string rkey, string text, int minute)
    {
        // The fake world is shared between tests, so each test's posts have their own keys.
        shared.World.AddBlueskyPost(handle, rkey, text);
        await factory.Services.GetRequiredService<Listener>().HandleAsync(Events.Post(did, rkey, Events.Us(15, minute)), Ct);
        var scorer = factory.Services.GetRequiredService<Scorer>();
        await scorer.RefreshAsync(Ct);
        await scorer.ScoreWaitingAsync(Ct);
        return Events.PostUri(did, rkey);
    }

    [Fact]
    public async Task The_api_needs_a_token_and_a_role_and_changing_needs_the_role_that_changes()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(roles: null).GetAsync("/desk/api/feed", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("Social.Images.Write").GetAsync("/desk/api/feed", Ct)).StatusCode);

        var reader = Client("Social.Read");
        Assert.False((await Json(await reader.GetAsync("/desk/api/me", Ct)))["canChange"]!.GetValue<bool>());
        await Json(await reader.GetAsync("/desk/api/feed", Ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(
            "/desk/api/marks", new { post = Events.PostUri(Events.Rep, "d0"), mark = "less" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync("/desk/api/follows", new { did = Events.Rep }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.DeleteAsync($"/desk/api/follows?did={Events.Rep}", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_three_views_show_what_the_feed_keeps_what_it_leaves_out_and_what_is_close_to_the_line()
    {
        await Follow(Events.Reporter, "news");
        var vote = await Posted("reporter.example.com", Events.Reporter, "d1-vote", Vote, 1);
        var match = await Posted("reporter.example.com", Events.Reporter, "d1-match", Match, 2);

        var kept = await Feed();
        var leftOut = await Feed("?view=not");

        Assert.Equal([vote], Posts(kept));
        Assert.Equal([match], Posts(leftOut));
        Assert.Equal("kept", kept["posts"]![0]!["verdict"]!.GetValue<string>());
        Assert.True(kept["posts"]![0]!["score"]!.GetValue<double>() > 0);
        Assert.Equal("left out", leftOut["posts"]![0]!["verdict"]!.GetValue<string>());
        Assert.Equal("news", kept["posts"]![0]!["by"]!["kind"]!.GetValue<string>());
        Assert.Equal("reporter.example.com", kept["posts"]![0]!["by"]!["handle"]!.GetValue<string>());
        Assert.Equal(1, kept["counts"]!["euthyna"]!["all"]!.GetValue<long>());
        Assert.Equal(1, kept["counts"]!["not"]!["all"]!.GetValue<long>());
        // Neither score is near the line, so nothing is borderline.
        Assert.Empty(Posts(await Feed("?view=borderline")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync("/desk/api/feed?view=everything", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_members_post_is_always_kept_whatever_it_scores()
    {
        await Follow(Events.Rep, "member");
        var match = await Posted("rep.example.com", Events.Rep, "d2-match", Match, 1);

        var kept = await Feed();

        Assert.Equal([match], Posts(kept));
        Assert.Equal("always kept", kept["posts"]![0]!["verdict"]!.GetValue<string>());
        Assert.Empty(Posts(await Feed("?view=not")));
    }

    [Fact]
    public async Task A_mark_shows_on_the_post_counts_as_an_example_and_can_be_taken_back()
    {
        await Follow(Events.Reporter, "news");
        var vote = await Posted("reporter.example.com", Events.Reporter, "d3-vote", Vote, 1);
        var other = await Posted("reporter.example.com", Events.Reporter, "d3-other", Vote + " again", 2);

        var marked = await Mark(vote, "less");

        Assert.Equal("less", marked["mark"]!.GetValue<string>());
        Assert.Equal(1, marked["agreement"]!["markedLess"]!.GetValue<int>());
        var feed = await Feed();
        Assert.Equal("less", feed["posts"]!.AsArray().Single(p => p!["post"]!.GetValue<string>() == vote)!["mark"]!.GetValue<string>());
        Assert.Null(feed["posts"]!.AsArray().Single(p => p!["post"]!.GetValue<string>() == other)!["mark"]);
        Assert.Equal(2, feed["counts"]!["euthyna"]!["all"]!.GetValue<long>());
        Assert.Equal(1, feed["counts"]!["euthyna"]!["unmarked"]!.GetValue<long>());
        Assert.Equal([other], Posts(await Feed("?unmarked=true")));
        // The marked post is now the closest example of what doesn't belong to a post that says the same.
        var why = await Json(await Client().GetAsync($"/desk/api/why?post={Uri.EscapeDataString(other)}", Ct));
        Assert.Equal(vote, why["doesNotBelong"]![0]!["post"]!.GetValue<string>());
        Assert.NotNull(why["doesNotBelong"]![0]!["markedAt"]);
        Assert.NotNull(why["belongs"]![0]!["topicLine"]);

        // The later mark decides, and "none" takes the mark back.
        Assert.Equal("more", (await Mark(vote, "more"))["mark"]!.GetValue<string>());
        var cleared = await Mark(vote, "none");

        Assert.Null(cleared["mark"]);
        Assert.Equal(0, cleared["agreement"]!["markedMore"]!.GetValue<int>());
        Assert.Equal(0, cleared["agreement"]!["markedLess"]!.GetValue<int>());
        Assert.Equal(2, (await Feed())["counts"]!["euthyna"]!["unmarked"]!.GetValue<long>());
        Assert.Empty(factory.Services.GetRequiredService<Scorer>().Examples);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsJsonAsync("/desk/api/marks", new { post = "https://example.com/p", mark = "less" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsJsonAsync("/desk/api/marks", new { post = vote, mark = "maybe" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_page_ends_with_a_cursor_for_the_next()
    {
        await Follow(Events.Reporter, "news");
        var first = await Posted("reporter.example.com", Events.Reporter, "d4-a", Vote, 1);
        var second = await Posted("reporter.example.com", Events.Reporter, "d4-b", Vote + " today", 2);

        var page = await Feed("?limit=1");
        var next = await Feed($"?limit=1&cursor={page["cursor"]!.GetValue<string>()}");

        Assert.Equal([second], Posts(page));
        Assert.Equal([first], Posts(next));
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync("/desk/api/feed?cursor=abc", Ct)).StatusCode);
    }

    [Fact]
    public async Task An_account_is_added_to_the_follow_list_given_a_kind_and_taken_off()
    {
        var before = await Json(await Client().GetAsync($"/desk/api/account?did={Events.Rep}", Ct));
        Assert.False(before["followed"]!.GetValue<bool>());

        await Follow(Events.Rep);
        var added = await Json(await Client().GetAsync($"/desk/api/account?did={Events.Rep}", Ct));
        // The handle is the one Bluesky gives for the DID, and the kind is "other" until said.
        Assert.True(added["followed"]!.GetValue<bool>());
        Assert.Equal("rep.example.com", added["handle"]!.GetValue<string>());
        Assert.Equal("other", added["kind"]!.GetValue<string>());

        await Follow(Events.Rep, "member");
        Assert.Equal("member", (await Json(await Client().GetAsync($"/desk/api/account?did={Events.Rep}", Ct)))["kind"]!.GetValue<string>());

        await Json(await Client().DeleteAsync($"/desk/api/follows?did={Events.Rep}", Ct));
        Assert.False((await Json(await Client().GetAsync($"/desk/api/account?did={Events.Rep}", Ct)))["followed"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PutAsJsonAsync("/desk/api/follows", new { did = "did:plc:nobody" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().PutAsJsonAsync("/desk/api/follows", new { did = Events.Rep, kind = "friend" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_pages_documents_are_open_and_name_the_address_the_service_was_reached_at()
    {
        var open = Client(roles: null);

        var config = await Json(await open.GetAsync("/desk/config.json", Ct));
        var metadata = await Json(await open.GetAsync("/desk/client-metadata.json", Ct));

        Assert.Equal("http://localhost/desk/signin", config["signIn"]!["redirectUri"]!.GetValue<string>());
        Assert.Equal("0b188d53-6c89-4e94-b073-9e15b72156de", config["signIn"]!["clientId"]!.GetValue<string>());
        Assert.Equal("http://localhost/desk/client-metadata.json", metadata["client_id"]!.GetValue<string>());
        Assert.Equal(metadata["client_id"]!.GetValue<string>(), config["bluesky"]!["clientId"]!.GetValue<string>());
        Assert.Equal(["http://localhost/desk/"], metadata["redirect_uris"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal("none", metadata["token_endpoint_auth_method"]!.GetValue<string>());
        Assert.True(metadata["dpop_bound_access_tokens"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Redirect, (await open.GetAsync("/desk", Ct)).StatusCode);
    }
}
