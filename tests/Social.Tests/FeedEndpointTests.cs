using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>
/// The feed as Bluesky asks for it, and the follow list as an agent keeps
/// it, over stand-ins for Bluesky. Every account and post is made up.
/// </summary>
public sealed class FeedEndpointTests : IClassFixture<McpEndpointTests.Factory>, IDisposable
{
    private const string Us = "did:web:localhost";
    private const string OurFeed = "at://did:plc:7zuwz6y53rxw5g3bm7qo4sgt/app.bsky.feed.generator/euthyna";
    private const string Viewer = "did:plc:viewer";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly McpEndpointTests.Factory shared;
    private readonly WebApplicationFactory<Program> factory;
    private readonly KnownKeys keys = new();
    private readonly ViewerKey key = new();
    private readonly ViewerKey strangersKey = new();

    public FeedEndpointTests(McpEndpointTests.Factory shared)
    {
        this.shared = shared;
        shared.World.Handles["projecteuthyna.com"] = "did:plc:7zuwz6y53rxw5g3bm7qo4sgt";
        shared.World.Handles["rep.example.com"] = Events.Rep;
        shared.World.Handles["reporter.example.com"] = Events.Reporter;
        shared.World.Handles["viewer.example.com"] = Viewer;
        keys.Keys[Viewer] = key.Multibase;
        keys.Keys[Events.Stranger] = strangersKey.Multibase;
        // Each test gets its own copy of the service, so its own follow list and feed.
        factory = shared.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Listening:FeedViewers", "@viewer.example.com");
            builder.ConfigureTestServices(services => services.AddSingleton<IDidKeys>(keys));
        });
    }

    public void Dispose()
    {
        factory.Dispose();
        key.Dispose();
        strangersKey.Dispose();
    }

    private async Task<McpClient> Connect(string roles = "Social.Read,Social.Posts.Write")
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static async Task<JsonElement> Call(McpClient client, string tool, object? arguments = null)
    {
        var result = await client.CallToolAsync(
            tool,
            arguments is null ? null : JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object?)a.Value),
            cancellationToken: Ct);
        Assert.False(result.IsError == true, string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        return result.StructuredContent!.Value;
    }

    private async Task<JsonNode> Skeleton(string? token, string query = "")
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get, $"/xrpc/app.bsky.feed.getFeedSkeleton?feed={Uri.EscapeDataString(OurFeed)}{query}");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        var response = await factory.CreateClient().SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    private string ViewersToken() => key.Token(Viewer, Us, Now.AddMinutes(1));

    private async Task Hear(byte[] made) => await factory.Services.GetRequiredService<Listener>().HandleAsync(made, Ct);

    [Fact]
    public async Task The_service_says_who_it_is_and_which_feed_it_serves()
    {
        var http = factory.CreateClient();

        var did = JsonNode.Parse(await http.GetStringAsync("/.well-known/did.json", Ct))!;
        Assert.Equal(Us, did["id"]!.GetValue<string>());
        Assert.Equal("BskyFeedGenerator", did["service"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("https://localhost", did["service"]![0]!["serviceEndpoint"]!.GetValue<string>());

        var described = JsonNode.Parse(await http.GetStringAsync("/xrpc/app.bsky.feed.describeFeedGenerator", Ct))!;
        Assert.Equal(Us, described["did"]!.GetValue<string>());
        Assert.Equal(OurFeed, described["feeds"]![0]!["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_feed_that_isnt_ours_is_refused()
    {
        var response = await factory.CreateClient().GetAsync(
            "/xrpc/app.bsky.feed.getFeedSkeleton?feed=at://did:plc:someone/app.bsky.feed.generator/other", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("UnknownFeed", JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_viewer_scrolls_the_followed_accounts_posts_newest_first_and_nobody_else_sees_any()
    {
        await using var client = await Connect();
        await Call(client, "add_to_follow_list", new { accounts = new[] { "@rep.example.com", "https://bsky.app/profile/reporter.example.com" } });
        await Hear(Events.Post(Events.Rep, "p1", Events.Us(15, 1)));
        await Hear(Events.Post(Events.Stranger, "p2", Events.Us(15, 2)));
        await Hear(Events.Repost(Events.Reporter, "r1", Events.Us(15, 3), Events.PostUri(Events.Stranger, "p2")));
        await Hear(Events.Post(Events.Rep, "p3", Events.Us(15, 4)));

        var first = await Skeleton(ViewersToken(), "&limit=2");
        var second = await Skeleton(ViewersToken(), $"&limit=2&cursor={first["cursor"]}");

        Assert.Equal(
            [Events.PostUri(Events.Rep, "p3"), Events.PostUri(Events.Stranger, "p2")],
            first["feed"]!.AsArray().Select(i => i!["post"]!.GetValue<string>()));
        Assert.Null(first["feed"]![0]!["reason"]);
        Assert.Equal("app.bsky.feed.defs#skeletonReasonRepost", first["feed"]![1]!["reason"]!["$type"]!.GetValue<string>());
        Assert.Equal($"at://{Events.Reporter}/app.bsky.feed.repost/r1", first["feed"]![1]!["reason"]!["repost"]!.GetValue<string>());
        Assert.Equal([Events.PostUri(Events.Rep, "p1")], second["feed"]!.AsArray().Select(i => i!["post"]!.GetValue<string>()));
        Assert.Null(second["cursor"]);

        // Someone signed out, and someone signed in who the feed isn't for.
        Assert.Empty((await Skeleton(null))["feed"]!.AsArray());
        Assert.Empty((await Skeleton(strangersKey.Token(Events.Stranger, Us, Now.AddMinutes(1))))["feed"]!.AsArray());
        Assert.Empty((await Skeleton(strangersKey.Token(Viewer, Us, Now.AddMinutes(1))))["feed"]!.AsArray());
    }

    [Fact]
    public async Task The_follow_list_is_added_to_read_and_taken_from()
    {
        await using var client = await Connect();

        var added = await Call(client, "add_to_follow_list", new { accounts = new[] { "rep.example.com", "nobody.example.com", Events.Reporter } });

        Assert.Equal(["@rep.example.com", "@reporter.example.com"], added.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("handle").GetString()));
        Assert.Equal(["nobody.example.com"], added.GetProperty("notFound").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(2, added.GetProperty("count").GetInt32());

        var again = await Call(client, "add_to_follow_list", new { accounts = new[] { "@Rep.Example.com" } });
        Assert.Empty(again.GetProperty("accounts").EnumerateArray());
        Assert.Equal(["@rep.example.com"], again.GetProperty("alreadyThere").EnumerateArray().Select(a => a.GetString()));

        var list = await Call(client, "follow_list");
        Assert.Equal([Events.Rep, Events.Reporter], list.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("did").GetString()).Order());

        await Hear(Events.Post(Events.Rep, "p1", Events.Us(15, 1)));
        var removed = await Call(client, "remove_from_follow_list", new { accounts = new[] { "@rep.example.com", "stranger.example.com" } });
        Assert.Equal(["@rep.example.com"], removed.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("handle").GetString()));
        Assert.Equal(["stranger.example.com"], removed.GetProperty("notFound").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(1, removed.GetProperty("count").GetInt32());
        Assert.Empty((await Skeleton(ViewersToken()))["feed"]!.AsArray());
        // Nothing was followed on Bluesky.
        Assert.DoesNotContain(shared.World.BlueskyActs.Keys, k => k.Collection == "app.bsky.graph.follow" && k.Subject == Events.Rep);
    }

    [Fact]
    public async Task Publishing_writes_the_feeds_record_pointing_at_this_service()
    {
        await using var client = await Connect();
        shared.World.BlueskyPut.Clear();

        var before = await Call(client, "feed_status");
        Assert.False(before.GetProperty("feed").GetProperty("published").GetBoolean());

        var published = await Call(client, "publish_feed", new { name = "Euthyna Feed", description = "A made-up description." });

        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/feed/euthyna", published.GetProperty("url").GetString());
        var record = shared.World.BlueskyPut[("app.bsky.feed.generator", "euthyna")];
        Assert.Equal(
            (Us, "Euthyna Feed", "A made-up description.", "2026-12-09T17:00:00.000Z"),
            (record["did"]!.GetValue<string>(), record["displayName"]!.GetValue<string>(),
             record["description"]!.GetValue<string>(), record["createdAt"]!.GetValue<string>()));

        var after = await Call(client, "feed_status");
        Assert.True(record["acceptsInteractions"]!.GetValue<bool>());
        Assert.True(after.GetProperty("feed").GetProperty("published").GetBoolean());
        Assert.True(after.GetProperty("feed").GetProperty("takesSignals").GetBoolean());
        Assert.Equal("A made-up description.", after.GetProperty("feed").GetProperty("description").GetString());
        Assert.Equal(Us, after.GetProperty("feed").GetProperty("serviceDid").GetString());
        Assert.Equal(1, after.GetProperty("viewers").GetInt32());
        Assert.False(after.GetProperty("reader").GetProperty("enabled").GetBoolean());

        var tooLong = await client.CallToolAsync(
            "publish_feed", new Dictionary<string, object?> { ["name"] = new string('a', 25), ["description"] = "A made-up description." },
            cancellationToken: Ct);
        Assert.True(tooLong.IsError);
    }

    [Fact]
    public async Task A_record_published_before_signals_is_reported_as_not_taking_them()
    {
        await using var client = await Connect();
        await Call(client, "add_to_follow_list", new { accounts = new[] { "rep.example.com" } });
        shared.World.BlueskyPut.Clear();
        shared.World.BlueskyPut[("app.bsky.feed.generator", "euthyna")] = new JsonObject
        {
            ["did"] = Us, ["displayName"] = "Euthyna Feed", ["description"] = "A made-up description.",
        };

        var status = await Call(client, "feed_status");

        // With its name and description, which publishing again to turn signals on has to repeat.
        Assert.False(status.GetProperty("feed").GetProperty("takesSignals").GetBoolean());
        Assert.Equal("Euthyna Feed", status.GetProperty("feed").GetProperty("name").GetString());
        Assert.Equal("A made-up description.", status.GetProperty("feed").GetProperty("description").GetString());
    }

    private async Task<HttpResponseMessage> Send(string? token, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/app.bsky.feed.sendInteractions")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await factory.CreateClient().SendAsync(request, Ct);
    }

    private static string Interactions(params (string Post, string Event)[] sent) => Interactions(OurFeed, sent);

    private static string Interactions(string? feed, params (string Post, string Event)[] sent)
    {
        var body = new JsonObject
        {
            ["interactions"] = new JsonArray([.. sent.Select(s => (JsonNode)new JsonObject
            {
                ["item"] = s.Post, ["event"] = "app.bsky.feed.defs#" + s.Event, ["feedContext"] = "made-up", ["viewContext"] = "feed",
            })]),
        };
        if (feed is not null)
        {
            body["feed"] = feed;
        }
        return body.ToJsonString();
    }

    /// <summary>The signals feed_status counts, as "event count" in the order of the events' names.</summary>
    private async Task<string[]> Signals()
    {
        await using var client = await Connect("Social.Read");
        var signals = (await Call(client, "feed_status")).GetProperty("signals");
        var byEvent = signals.GetProperty("byEvent").EnumerateObject().Select(e => $"{e.Name} {e.Value.GetInt64()}").ToArray();
        Assert.Equal(signals.GetProperty("total").GetInt64(), signals.GetProperty("byEvent").EnumerateObject().Sum(e => e.Value.GetInt64()));
        return byEvent;
    }

    [Fact]
    public async Task What_the_viewer_did_with_the_feeds_posts_is_kept_by_event()
    {
        var token = key.Token(Viewer, Us, Now.AddMinutes(1), call: FeedViewers.Interactions);

        var response = await Send(token, Interactions(
            (Events.PostUri(Events.Rep, "p1"), "requestMore"),
            (Events.PostUri(Events.Rep, "p2"), "requestLess"),
            (Events.PostUri(Events.Rep, "p3"), "requestLess"),
            (Events.PostUri(Events.Rep, "p4"), "interactionSeen"),
            (Events.PostUri(Events.Rep, "p5"), "interactionLike"),
            (Events.PostUri(Events.Rep, "p5"), "clickthroughItem"),
            (Events.PostUri(Events.Rep, "p5"), "interactionFollow"),
            (Events.PostUri(Events.Rep, "p5"), "anEventBlueskyAddsLater"),
            (Events.PostUri(Events.Rep, "p5"), "not an event"),
            ("https://example.com/not-a-post", "requestMore")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{}", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            ["anEventBlueskyAddsLater 1", "clickthroughItem 1", "interactionFollow 1", "interactionLike 1", "interactionSeen 1", "requestLess 2", "requestMore 1"],
            await Signals());

        // A change of mind is one more signal: the earlier one stays. The feed needn't be named.
        await Send(token, Interactions(null, (Events.PostUri(Events.Rep, "p2"), "requestMore"), (Events.PostUri(Events.Rep, "p4"), "interactionSeen")));
        // Signals for some other feed aren't ours.
        await Send(token, Interactions("at://did:plc:someone/app.bsky.feed.generator/other", (Events.PostUri(Events.Rep, "p2"), "requestMore")));
        Assert.Equal(
            ["anEventBlueskyAddsLater 1", "clickthroughItem 1", "interactionFollow 1", "interactionLike 1", "interactionSeen 2", "requestLess 2", "requestMore 2"],
            await Signals());
    }

    [Fact]
    public async Task Signals_from_anyone_else_are_answered_and_not_kept()
    {
        var sent = Interactions((Events.PostUri(Events.Rep, "p1"), "requestMore"));

        // Signed out; signed in but not who the feed is for; the viewer's name under another key; a token for another call.
        foreach (var token in new[]
        {
            null,
            strangersKey.Token(Events.Stranger, Us, Now.AddMinutes(1), call: FeedViewers.Interactions),
            strangersKey.Token(Viewer, Us, Now.AddMinutes(1), call: FeedViewers.Interactions),
            key.Token(Viewer, Us, Now.AddMinutes(1)),
        })
        {
            var response = await Send(token, sent);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{}", await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(await Signals());
    }

    [Fact]
    public async Task Signals_that_arent_what_the_app_sends_are_refused_or_passed_over()
    {
        var token = key.Token(Viewer, Us, Now.AddMinutes(1), call: FeedViewers.Interactions);

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(token, "not json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(token, "")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(token, new string(' ', 300 * 1024))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(token, "[]")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(token, """{"interactions":[7,null,{"item":7,"event":"app.bsky.feed.defs#requestMore"},{"event":"app.bsky.feed.defs#requestMore"},{"item":"at://did:plc:rep/app.bsky.feed.post/p1","event":"elsewhere#requestMore"},{"item":"at://did:plc:rep/app.bsky.feed.post/p1"}]}""")).StatusCode);
        Assert.Empty(await Signals());
    }

    [Fact]
    public async Task Reading_the_list_doesnt_let_an_agent_change_it()
    {
        await using var reader = await Connect("Social.Read");

        await Call(reader, "follow_list");
        // The SDK answers a tool the caller may not use with a protocol error.
        await Assert.ThrowsAnyAsync<ModelContextProtocol.McpException>(async () => await reader.CallToolAsync(
            "add_to_follow_list", new Dictionary<string, object?> { ["accounts"] = new[] { "rep.example.com" } }, cancellationToken: Ct));
    }
}
