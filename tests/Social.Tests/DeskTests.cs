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
/// What the Social Desk's pages ask the service for, over a stand-in for the
/// embedding model. Every account and post is made up.
/// </summary>
public sealed class DeskTests : IClassFixture<McpEndpointTests.Factory>, IDisposable
{
    private const string Vote = "Senators and representatives cast votes on bills after hearings in committees";
    private const string Match = "The teams played two games and the players kept the scores close";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> factory;

    public DeskTests(McpEndpointTests.Factory shared)
    {
        // Each test gets its own copy of the service, so its own channels, posts and marks.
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

    private const string Agenda = "agenda";

    private Scorer Scorer => factory.Services.GetRequiredService<Scorer>();

    /// <summary>Makes the test's channel: votes belong, matches don't.</summary>
    private async Task<JsonNode> Define(string[]? belongs = null, string[]? doesNotBelong = null) =>
        await Json(await Client().PutAsJsonAsync("/desk/api/channel", new
        {
            channel = Agenda, name = "Agenda", belongs = belongs ?? [Vote], doesNotBelong = doesNotBelong ?? [Match], line = 0, minCloseness = 0.4,
        }, Ct));

    private async Task<JsonNode> Feed(string query = "") => await Json(await Client().GetAsync($"/desk/api/posts?channel={Agenda}{query}", Ct));

    private static string[] Posts(JsonNode feed) => [.. feed["posts"]!.AsArray().Select(p => p!["post"]!.GetValue<string>())];

    private async Task<JsonNode> Mark(string post, string mark)
    {
        var marked = await Json(await Client().PostAsJsonAsync("/desk/api/marks", new { channel = Agenda, post, mark }, Ct));
        // The worker isn't running in a test, so the posts are scored again here.
        while (await Scorer.RescoreSomeAsync(Ct))
        {
        }
        return marked;
    }

    /// <summary>A made-up post, sent to be scored as the listener sends one, and scored.</summary>
    private async Task<string> Posted(string rkey, string text, int minute, string why = GateReasons.Publisher)
    {
        Assert.True(Scorer.Ask(new ToScore(Events.PostUri(Events.Reporter, rkey), Events.Reporter, Events.Us(15, minute), why, text)));
        await Scorer.ScoreWaitingAsync(50, TimeSpan.FromSeconds(1), Ct);
        return Events.PostUri(Events.Reporter, rkey);
    }

    [Fact]
    public async Task The_api_needs_a_token_and_a_role_and_changing_needs_the_role_that_changes()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(roles: null).GetAsync("/desk/api/channels", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("Social.Images.Write").GetAsync("/desk/api/channels", Ct)).StatusCode);
        await Define();

        var reader = Client("Social.Read");
        Assert.False((await Json(await reader.GetAsync("/desk/api/me", Ct)))["canChange"]!.GetValue<bool>());
        await Json(await reader.GetAsync("/desk/api/channels", Ct));
        await Json(await reader.GetAsync($"/desk/api/posts?channel={Agenda}", Ct));
        await Json(await reader.GetAsync($"/desk/api/account?did={Events.Rep}", Ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(
            "/desk/api/marks", new { channel = Agenda, post = Events.PostUri(Events.Rep, "d0"), mark = "less" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync(
            "/desk/api/channel", new { channel = Agenda, name = "Agenda", belongs = new[] { Match }, doesNotBelong = new[] { Vote } }, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_channels_come_with_their_sentences_and_counts_and_the_first_is_made_when_there_is_none()
    {
        var first = await Json(await Client().GetAsync("/desk/api/channels", Ct));

        var agenda = Assert.Single(first["channels"]!.AsArray())!;
        Assert.True(first["scoring"]!.GetValue<bool>());
        Assert.Equal(("legislative-agenda", "Legislative agenda"), (agenda["key"]!.GetValue<string>(), agenda["name"]!.GetValue<string>()));
        Assert.Equal(6, agenda["belongs"]!.AsArray().Count);
        Assert.Equal((0, 0.3), (agenda["line"]!.GetValue<double>(), agenda["minCloseness"]!.GetValue<double>()));

        await Define();
        await Posted("c1", Vote, 1);
        var both = await Json(await Client().GetAsync("/desk/api/channels", Ct));

        var made = both["channels"]!.AsArray().Single(c => c!["key"]!.GetValue<string>() == Agenda)!;
        Assert.Equal(2, both["channels"]!.AsArray().Count);
        Assert.Equal([Vote], made["belongs"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal((1, 0, 0.4), (made["posts"]!.GetValue<long>(), made["justOutside"]!.GetValue<long>(), made["minCloseness"]!.GetValue<double>()));
    }

    [Fact]
    public async Task Changing_a_channel_keeps_what_wasnt_given_scores_its_posts_again_and_refuses_what_it_cant_take()
    {
        await Define();
        var vote = await Posted("s1", Vote, 1);

        var changed = await Json(await Client().PutAsJsonAsync(
            "/desk/api/channel", new { channel = Agenda, belongs = new[] { " " + Match + " ", "" }, doesNotBelong = new[] { Vote } }, Ct));
        while (await Scorer.RescoreSomeAsync(Ct))
        {
        }

        Assert.Equal(("Agenda", 0.4, true), (changed["name"]!.GetValue<string>(), changed["minCloseness"]!.GetValue<double>(), changed["rescoring"]!.GetValue<bool>()));
        Assert.Equal([Match], changed["belongs"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.DoesNotContain(vote, Posts(await Feed()));

        async Task Refused(object body) =>
            Assert.Equal(HttpStatusCode.BadRequest, (await Client().PutAsJsonAsync("/desk/api/channel", body, Ct)).StatusCode);
        await Refused(new { channel = Agenda, belongs = Array.Empty<string>(), doesNotBelong = new[] { Vote } });
        await Refused(new { channel = Agenda, belongs = new[] { Match }, doesNotBelong = Enumerable.Repeat("x", 13).Select((x, i) => x + i).ToArray() });
        await Refused(new { channel = Agenda, belongs = new[] { new string('x', 301) }, doesNotBelong = new[] { Vote } });
        await Refused(new { channel = Agenda, belongs = new[] { Match }, doesNotBelong = new[] { Vote }, line = 2 });
        await Refused(new { channel = "Not A Key", name = "New", belongs = new[] { Match }, doesNotBelong = new[] { Vote } });
        // A new channel needs a name.
        await Refused(new { channel = "new-one", belongs = new[] { Match }, doesNotBelong = new[] { Vote } });
    }

    [Fact]
    public async Task The_two_views_show_what_is_in_the_channel_and_what_just_missed_it()
    {
        await Define();
        var vote = await Posted("d1-vote", Vote, 1);
        var near = await Posted("d1-near", "Senators cast lots about weather tomorrow morning", 2, GateReasons.Draw);
        await Posted("d1-match", Match, 3);

        var kept = await Feed();
        var outside = await Feed("&view=outside");

        Assert.Equal([vote], Posts(kept));
        Assert.Equal([near], Posts(outside));
        var post = kept["posts"]![0]!;
        Assert.Equal((Events.Reporter, "publisher", 1.0, 1.0), (
            post["by"]!.GetValue<string>(), post["why"]!.GetValue<string>(), post["score"]!.GetValue<double>(), post["closeness"]!.GetValue<double>()));
        Assert.Null(post["mark"]);
        Assert.Equal("draw", outside["posts"]![0]!["why"]!.GetValue<string>());
        Assert.InRange(outside["posts"]![0]!["closeness"]!.GetValue<double>(), 0.35, 0.4);
        Assert.Equal((1, 1), (kept["counts"]!["in"]!["all"]!.GetValue<long>(), kept["counts"]!["outside"]!["all"]!.GetValue<long>()));
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync($"/desk/api/posts?channel={Agenda}&view=everything", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync("/desk/api/posts?channel=nothing", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_mark_shows_on_the_post_counts_as_an_example_and_can_be_taken_back()
    {
        await Define();
        var vote = await Posted("d3-vote", Vote, 1);
        var other = await Posted("d3-other", Vote + " again", 2);

        var marked = await Mark(vote, "less");

        Assert.Equal("less", marked["mark"]!.GetValue<string>());
        Assert.Equal(1, marked["agreement"]!["markedLess"]!.GetValue<int>());
        var feed = await Feed();
        Assert.Equal("less", feed["posts"]!.AsArray().Single(p => p!["post"]!.GetValue<string>() == vote)!["mark"]!.GetValue<string>());
        Assert.Null(feed["posts"]!.AsArray().Single(p => p!["post"]!.GetValue<string>() == other)!["mark"]);
        Assert.Equal(2, feed["counts"]!["in"]!["all"]!.GetValue<long>());
        Assert.Equal(1, feed["counts"]!["in"]!["unmarked"]!.GetValue<long>());
        Assert.Equal([other], Posts(await Feed("&unmarked=true")));
        // The marked post is now the closest example of what doesn't belong to a post that says the same.
        var why = await Json(await Client().GetAsync($"/desk/api/why?channel={Agenda}&post={Uri.EscapeDataString(other)}", Ct));
        Assert.True(why["scored"]!.GetValue<bool>());
        Assert.Equal(vote, why["doesNotBelong"]![0]!["post"]!.GetValue<string>());
        Assert.NotNull(why["doesNotBelong"]![0]!["markedAt"]);
        Assert.Equal(Vote, why["belongs"]![0]!["sentence"]!.GetValue<string>());
        Assert.Equal(("publisher", 0.4), (why["why"]!.GetValue<string>(), why["minCloseness"]!.GetValue<double>()));
        Assert.True(why["now"]!.GetValue<double>() < 0.6);

        // The later mark decides, and "none" takes the mark back.
        Assert.Equal("more", (await Mark(vote, "more"))["mark"]!.GetValue<string>());
        var cleared = await Mark(vote, "none");

        Assert.Null(cleared["mark"]);
        Assert.Equal(0, cleared["agreement"]!["markedMore"]!.GetValue<int>());
        Assert.Equal(0, cleared["agreement"]!["markedLess"]!.GetValue<int>());
        Assert.Equal(2, (await Feed())["counts"]!["in"]!["unmarked"]!.GetValue<long>());
        Assert.Empty(Scorer.Examples);

        async Task Refused(object body) =>
            Assert.Equal(HttpStatusCode.BadRequest, (await Client().PostAsJsonAsync("/desk/api/marks", body, Ct)).StatusCode);
        await Refused(new { channel = Agenda, post = "https://example.com/p", mark = "less" });
        await Refused(new { channel = Agenda, post = vote, mark = "maybe" });
        await Refused(new { channel = "nothing", post = vote, mark = "less" });
        // A post the service doesn't hold has no numbers to be an example with.
        await Refused(new { channel = Agenda, post = Events.PostUri(Events.Stranger, "never"), mark = "less" });
        var unheld = await Json(await Client().GetAsync($"/desk/api/why?channel={Agenda}&post={Uri.EscapeDataString(Events.PostUri(Events.Stranger, "never"))}", Ct));
        Assert.False(unheld["scored"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_page_ends_with_a_cursor_for_the_next()
    {
        await Define();
        var first = await Posted("d4-a", Vote, 1);
        var second = await Posted("d4-b", Vote + " today", 2);

        var page = await Feed("&limit=1");
        var next = await Feed($"&limit=1&cursor={Uri.EscapeDataString(page["cursor"]!.GetValue<string>())}");

        Assert.Equal([second], Posts(page));
        Assert.Equal([first], Posts(next));
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync($"/desk/api/posts?channel={Agenda}&cursor=abc", Ct)).StatusCode);
    }

    [Fact]
    public async Task An_account_comes_with_what_was_counted_of_it_and_why_its_posts_are_scored()
    {
        var before = await Json(await Client().GetAsync($"/desk/api/account?did={Events.Reporter}", Ct));
        Assert.False(before["counted"]!.GetValue<bool>());
        Assert.Equal(50, before["drawOneIn"]!.GetValue<int>());

        var tallies = factory.Services.GetRequiredService<Tallies>();
        for (var i = 0; i < 12; i++)
        {
            tallies.Posted(Events.Reporter, Events.Us(15, i), original: i > 0, site: i > 1 ? "news.example.com" : null);
        }
        tallies.Responded(Events.Reporter, Events.Us(15, 30));
        tallies.Posted(Events.Stranger, Events.Us(15, 31), true, null);

        var counted = await Json(await Client().GetAsync($"/desk/api/account?did={Events.Reporter}", Ct));
        var stranger = await Json(await Client().GetAsync($"/desk/api/account?did={Events.Stranger}", Ct));

        Assert.Equal((true, "publisher", "news.example.com"), (counted["counted"]!.GetValue<bool>(), counted["why"]!.GetValue<string>(), counted["site"]!.GetValue<string>()));
        Assert.Equal((12, 11, 10, 1, 1), (
            counted["posts"]!.GetValue<double>(), counted["originals"]!.GetValue<double>(), counted["linked"]!.GetValue<double>(),
            counted["oneSite"]!.GetValue<double>(), counted["responsesADay"]!.GetValue<double>()));
        Assert.Equal((10, 25), (counted["needs"]!["posts"]!.GetValue<double>(), counted["needs"]!["responsesADay"]!.GetValue<double>()));
        Assert.NotNull(counted["countingSince"]);
        Assert.True(stranger["counted"]!.GetValue<bool>());
        Assert.Null(stranger["why"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client().GetAsync("/desk/api/account?did=someone", Ct)).StatusCode);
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
