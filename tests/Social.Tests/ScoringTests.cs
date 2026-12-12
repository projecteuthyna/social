using System.Net;
using System.Net.Http.Headers;
using System.Numerics.Tensors;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>
/// A stand-in for the embedding model: a text becomes a count of its words of
/// four letters or more, so two texts are alike as far as they share those.
/// Enough to test what is done with vectors without the model's file.
/// </summary>
public sealed class WordsEmbedder : IEmbedder
{
    private const int Width = 4096;

    public bool Ready => true;

    public string Model => "made-up-words";

    public float[] Embed(string text)
    {
        var vector = new float[Width];
        foreach (var word in text.ToLowerInvariant().Split(
            [' ', '\n', ',', '.', ':', ';', '!', '?'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 3))
        {
            // Not string.GetHashCode, which differs from run to run.
            var slot = 17u;
            foreach (var letter in word)
            {
                slot = slot * 31 + letter;
            }
            vector[slot % Width] += 1;
        }
        var length = TensorPrimitives.Norm(vector);
        if (length > 0)
        {
            TensorPrimitives.Divide(vector, length, vector);
        }
        return vector;
    }
}

public sealed class PostWordsTests
{
    [Fact]
    public void A_posts_words_are_its_text_its_links_card_its_images_descriptions_and_the_post_it_quotes()
    {
        var post = JsonNode.Parse(
            """
            {
              "uri": "at://did:plc:reporter/app.bsky.feed.post/p1",
              "record": {
                "text": "A made-up headline",
                "embed": {
                  "$type": "app.bsky.embed.recordWithMedia",
                  "media": {
                    "external": { "uri": "https://news.example.com/a", "title": "The card's title", "description": "The card's description" },
                    "images": [ { "alt": "A made-up chart" } ]
                  }
                }
              },
              "embed": { "record": { "record": { "value": { "text": "The quoted post" } } } }
            }
            """);

        Assert.Equal("A made-up headline\nThe card's title\nThe card's description\nA made-up chart\nThe quoted post", PostWords.Of(post));
    }

    [Fact]
    public void A_plain_quote_and_a_post_with_nothing_but_a_picture_are_read_too()
    {
        var quote = JsonNode.Parse("""{ "record": { "text": "Look at this" }, "embed": { "record": { "value": { "text": "The quoted post" } } } }""");
        var picture = JsonNode.Parse("""{ "record": { "text": "", "embed": { "images": [ { "alt": "" } ] } } }""");

        Assert.Equal("Look at this\nThe quoted post", PostWords.Of(quote));
        Assert.Equal("", PostWords.Of(picture));
    }
}

/// <summary>The real model, where SOCIAL_TEST_MODEL names the folder its files are in, as the workflow does; skipped elsewhere.</summary>
public sealed class OnnxEmbedderTests
{
    private static readonly string? Folder = Environment.GetEnvironmentVariable("SOCIAL_TEST_MODEL");

    private static OnnxEmbedder Model() => new(
        Options.Create(new ListeningOptions { ModelFolder = Folder! }), NullLogger<OnnxEmbedder>.Instance);

    [Fact]
    public void Texts_about_the_same_thing_come_out_closer_than_texts_about_different_things()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Folder), "SOCIAL_TEST_MODEL names no folder.");
        using var model = Model();
        Assert.True(model.Ready);

        var vote = model.Embed("The Senate voted 52 to 48 to advance the spending bill.");
        var hearing = model.Embed("A House committee held a hearing on the budget.");
        var match = model.Embed("The home side won the cup final after extra time.");

        Assert.Equal(384, vote.Length);
        Assert.Equal(1, TensorPrimitives.Norm(vote), 3);
        Assert.True(TensorPrimitives.Dot(vote, hearing) > TensorPrimitives.Dot(vote, match) + 0.1f);
    }

    [Fact]
    public void A_text_longer_than_the_model_reads_is_cut_short_and_an_empty_one_is_still_a_vector()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Folder), "SOCIAL_TEST_MODEL names no folder.");
        using var model = Model();

        var longText = model.Embed(string.Join(' ', Enumerable.Repeat("The committee met again to consider the bill.", 200)));
        var empty = model.Embed("");

        Assert.Equal(1, TensorPrimitives.Norm(longText), 3);
        Assert.Equal(384, empty.Length);
    }

    [Fact]
    public void Without_the_models_files_the_embedder_isnt_ready()
    {
        using var model = new OnnxEmbedder(
            Options.Create(new ListeningOptions { ModelFolder = Path.Combine(Path.GetTempPath(), "no-model-here") }), NullLogger<OnnxEmbedder>.Instance);

        Assert.False(model.Ready);
    }
}

/// <summary>Scoring the feed's posts, Euthyna Not, and the tools that show and steer the scoring. Every post is made up.</summary>
public sealed class ScoringTests : IClassFixture<McpEndpointTests.Factory>, IDisposable
{
    private const string Us = "did:web:localhost";
    private const string OurFeed = "at://did:plc:7zuwz6y53rxw5g3bm7qo4sgt/app.bsky.feed.generator/euthyna";
    private const string NotFeed = "at://did:plc:7zuwz6y53rxw5g3bm7qo4sgt/app.bsky.feed.generator/euthyna-not";
    private const string Viewer = "did:plc:viewer";
    private const string Vote = "Senators and representatives cast votes on bills after hearings in committees";
    private const string Match = "The teams played two games and the players kept the scores close";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly McpEndpointTests.Factory shared;
    private readonly WebApplicationFactory<Program> factory;
    private readonly KnownKeys keys = new();
    private readonly ViewerKey key = new();

    public ScoringTests(McpEndpointTests.Factory shared)
    {
        this.shared = shared;
        shared.World.Handles["projecteuthyna.com"] = "did:plc:7zuwz6y53rxw5g3bm7qo4sgt";
        shared.World.Handles["rep.example.com"] = Events.Rep;
        shared.World.Handles["reporter.example.com"] = Events.Reporter;
        shared.World.Handles["viewer.example.com"] = Viewer;
        keys.Keys[Viewer] = key.Multibase;
        factory = shared.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Listening:FeedViewers", "@viewer.example.com");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IDidKeys>(keys);
                services.AddSingleton<IEmbedder, WordsEmbedder>();
            });
        });
    }

    public void Dispose()
    {
        factory.Dispose();
        key.Dispose();
    }

    private Scorer Scorer => factory.Services.GetRequiredService<Scorer>();

    private IListeningStore Store => factory.Services.GetRequiredService<IListeningStore>();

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
        var result = await CallRaw(client, tool, arguments);
        Assert.False(result.IsError == true, Said(result));
        return result.StructuredContent!.Value;
    }

    private static async Task<CallToolResult> CallRaw(McpClient client, string tool, object? arguments = null) =>
        await client.CallToolAsync(
            tool,
            arguments is null ? null : JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object?)a.Value),
            cancellationToken: Ct);

    private static string Said(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    /// <summary>A made-up post by the representative, on Bluesky and heard from the stream.</summary>
    private async Task<string> Posted(string rkey, string text, int minute)
    {
        // The fake world is shared between tests, so each test's posts have their own keys.
        shared.World.AddBlueskyPost("rep.example.com", rkey, text);
        await factory.Services.GetRequiredService<Listener>().HandleAsync(Events.Post(Events.Rep, rkey, Events.Us(15, minute)), Ct);
        return Events.PostUri(Events.Rep, rkey);
    }

    private async Task Follow()
    {
        await using var client = await Connect();
        await Call(client, "add_to_follow_list", new { accounts = new[] { "@rep.example.com" } });
    }

    private async Task Score()
    {
        await Scorer.RefreshAsync(Ct);
        await Scorer.ScoreWaitingAsync(Ct);
    }

    private async Task Signal(string post, string happened, string feed = OurFeed)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/app.bsky.feed.sendInteractions")
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["feed"] = feed,
                    ["interactions"] = new JsonArray(new JsonObject { ["item"] = post, ["event"] = "app.bsky.feed.defs#" + happened }),
                }.ToJsonString(),
                System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Token(Viewer, Us, Now.AddMinutes(1), "app.bsky.feed.sendInteractions"));
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().SendAsync(request, Ct)).StatusCode);
    }

    private async Task<string[]> Skeleton(string feed)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/xrpc/app.bsky.feed.getFeedSkeleton?feed={Uri.EscapeDataString(feed)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Token(Viewer, Us, Now.AddMinutes(1)));
        var response = await factory.CreateClient().SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["feed"]!.AsArray().Select(i => i!["post"]!.GetValue<string>())];
    }

    [Fact]
    public async Task A_post_like_what_the_feed_is_for_scores_over_the_line_and_one_like_what_it_isnt_scores_under()
    {
        await Follow();
        var vote = await Posted("s1-vote", Vote, 1);
        var match = await Posted("s1-match", Match, 2);

        await Score();

        var scores = (await Store.ScoresAsync([vote, match], Ct)).ToDictionary(s => s.PostUri);
        Assert.True(scores[vote].Score > 0, $"{scores[vote].Score}");
        Assert.True(scores[match].Score < 0, $"{scores[match].Score}");
        Assert.Equal("made-up-words", scores[vote].Model);
        Assert.Empty(await Store.UnscoredAsync(10, Ct));
    }

    [Fact]
    public async Task Euthyna_Not_shows_the_posts_scored_under_the_line_and_the_feed_still_shows_every_post()
    {
        await Follow();
        var vote = await Posted("s2-vote", Vote, 1);
        var match = await Posted("s2-match", Match, 2);
        var unscored = await Posted("s2-late", Match, 3);
        await Score();
        var late = await Posted("s2-later", Match, 4);

        Assert.Equal([late, unscored, match, vote], await Skeleton(OurFeed));
        // A post with no score yet is on the feed and not on Euthyna Not.
        Assert.Equal([unscored, match], await Skeleton(NotFeed));

        var described = JsonNode.Parse(await factory.CreateClient().GetStringAsync("/xrpc/app.bsky.feed.describeFeedGenerator", Ct))!;
        Assert.Equal([OurFeed, NotFeed], described["feeds"]!.AsArray().Select(f => f!["uri"]!.GetValue<string>()));
    }

    [Fact]
    public async Task With_filtering_on_the_feed_leaves_out_what_Euthyna_Not_shows_and_switching_it_off_brings_it_back()
    {
        await using var client = await Connect();
        await Follow();
        var vote = await Posted("s10-vote", Vote, 1);
        var match = await Posted("s10-match", Match, 2);
        await Score();
        var late = await Posted("s10-late", Match, 3);
        Assert.Equal("off", (await Call(client, "feed_status")).GetProperty("scoring").GetProperty("filtering").GetString());

        var on = await Call(client, "set_feed_filtering", new { on = true });

        Assert.Equal("on", on.GetProperty("filtering").GetString());
        Assert.Equal(1, on.GetProperty("leftOut").GetInt64());
        // A post with no score yet is kept.
        Assert.Equal([late, vote], await Skeleton(OurFeed));
        Assert.Equal([match], await Skeleton(NotFeed));
        Assert.Equal("on", (await Call(client, "feed_status")).GetProperty("scoring").GetProperty("filtering").GetString());

        // A member's post is on the feed whatever it scores, and a new topic leaves the switch as it was.
        await Call(client, "set_account_kind", new { accounts = new[] { "rep.example.com" }, kind = "member" });
        Assert.Equal([late, match, vote], await Skeleton(OurFeed));
        await Call(client, "set_account_kind", new { accounts = new[] { "rep.example.com" }, kind = "other" });
        await Call(client, "set_feed_topic", new { belongs = Topic.Default.More, doesNotBelong = Topic.Default.Less });
        Assert.True(Scorer.Filtering);

        var off = await Call(client, "set_feed_filtering", new { on = false });

        Assert.Equal("off", off.GetProperty("filtering").GetString());
        Assert.Equal([late, match, vote], await Skeleton(OurFeed));
        Assert.Equal([match], await Skeleton(NotFeed));
    }

    [Fact]
    public async Task A_post_bluesky_no_longer_has_or_one_without_words_is_kept_without_a_score_and_not_asked_for_again()
    {
        await Follow();
        await factory.Services.GetRequiredService<Listener>().HandleAsync(Events.Post(Events.Rep, "s3-gone", Events.Us(15, 1)), Ct);
        var silent = await Posted("s3-silent", "", 2);

        await Score();

        Assert.Empty(await Store.UnscoredAsync(10, Ct));
        var scores = await Store.ScoresAsync([Events.PostUri(Events.Rep, "s3-gone"), silent], Ct);
        Assert.Equal(2, scores.Count);
        Assert.All(scores, s => Assert.Null(s.Score));
        Assert.Empty(await Skeleton(NotFeed));
    }

    [Fact]
    public async Task Show_less_on_a_post_leaves_the_next_post_like_it_out_and_show_more_on_Euthyna_Not_brings_its_kind_back()
    {
        await Follow();
        const string rally = "Thousands marched downtown carrying banners on Saturday";
        var first = await Posted("s4-first", rally, 1);
        await Score();
        var before = (await Store.ScoresAsync([first], Ct)).Single().Score!.Value;

        await Signal(first, "requestLess");
        var second = await Posted("s4-second", rally + " again", 2);
        await Score();

        var after = (await Store.ScoresAsync([second], Ct)).Single().Score!.Value;
        Assert.True(after < 0 && after < before - 0.2f, $"{before} then {after}");
        Assert.Contains(second, await Skeleton(NotFeed));
        // The marked post's own score stands: its mark teaches the scoring about the posts that follow.
        Assert.Equal(before, (await Store.ScoresAsync([first], Ct)).Single().Score!.Value);

        await Signal(second, "requestMore", NotFeed);
        await Signal(first, "requestMore", NotFeed);
        var third = await Posted("s4-third", rally + " once more", 3);
        await Score();

        Assert.True((await Store.ScoresAsync([third], Ct)).Single().Score > 0);
        Assert.DoesNotContain(third, await Skeleton(NotFeed));
    }

    [Fact]
    public async Task The_examples_are_one_for_each_marked_post_and_a_like_says_a_post_belongs()
    {
        await Follow();
        var liked = await Posted("s5-liked", Vote, 1);
        var changed = await Posted("s5-changed", Match, 2);
        var seen = await Posted("s5-seen", Match + " today", 3);
        await Score();

        await Signal(liked, "interactionLike");
        await Signal(changed, "requestMore");
        await Signal(changed, "interactionLike");
        await Signal(changed, "requestLess");
        await Signal(seen, "interactionSeen");
        await Signal(seen, "clickthroughItem");
        await Scorer.RefreshAsync(Ct);

        Assert.Equal(
            [(liked, true), (changed, false)],
            Scorer.Examples.Select(e => (e.PostUri, e.More)).OrderByDescending(e => e.More));
    }

    [Fact]
    public async Task Feed_status_says_how_often_the_scoring_agrees_with_the_viewer_without_counting_a_posts_own_mark()
    {
        await Follow();
        var votes = new[] { await Posted("s6-v1", Vote, 1), await Posted("s6-v2", Vote + " today", 2) };
        var matches = new[] { await Posted("s6-m1", Match, 3), await Posted("s6-m2", Match + " today", 4) };
        // A post nothing in the topic speaks for, marked less: alone, the scoring has no way to know.
        var odd = await Posted("s6-odd", "Thousands marched downtown carrying banners on Saturday", 5);
        await Score();
        foreach (var vote in votes)
        {
            await Signal(vote, "requestMore");
        }
        foreach (var match in matches)
        {
            await Signal(match, "requestLess");
        }
        await Signal(odd, "requestLess");

        await using var client = await Connect("Social.Read");
        var status = await Call(client, "feed_status");

        var scoring = status.GetProperty("scoring");
        Assert.True(scoring.GetProperty("ready").GetBoolean());
        Assert.Equal("off", scoring.GetProperty("filtering").GetString());
        Assert.Equal(5, scoring.GetProperty("scored").GetInt64());
        Assert.Equal(0, scoring.GetProperty("waiting").GetInt64());
        Assert.Equal(2, scoring.GetProperty("examples").GetProperty("belonging").GetInt32());
        Assert.Equal(3, scoring.GetProperty("examples").GetProperty("notBelonging").GetInt32());
        var agreement = scoring.GetProperty("agreement");
        Assert.Equal(2, agreement.GetProperty("markedMore").GetInt32());
        Assert.Equal(2, agreement.GetProperty("moreKept").GetInt32());
        Assert.Equal(3, agreement.GetProperty("markedLess").GetInt32());
        Assert.Equal(2, agreement.GetProperty("lessLeftOut").GetInt32());
        Assert.Equal(Topic.Default.More, scoring.GetProperty("topic").GetProperty("belongs").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/feed/euthyna-not", status.GetProperty("notFeed").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Scored_posts_lists_what_would_be_left_out_with_the_examples_each_score_came_from_and_none_of_a_posts_words()
    {
        await Follow();
        var vote = await Posted("s7-vote", Vote, 1);
        var match = await Posted("s7-match", Match, 2);
        var marked = await Posted("s7-marked", Match + " today", 3);
        await Score();
        await Signal(marked, "requestLess");

        await using var client = await Connect("Social.Read");
        var leftOut = await Call(client, "scored_posts");
        var kept = await Call(client, "scored_posts", new { which = "kept" });
        var all = await Call(client, "scored_posts", new { which = "all", limit = 2 });

        var posts = leftOut.GetProperty("posts").EnumerateArray().ToList();
        Assert.Equal(
            [$"https://bsky.app/profile/{Events.Rep}/post/s7-marked", $"https://bsky.app/profile/{Events.Rep}/post/s7-match"],
            posts.Select(p => p.GetProperty("url").GetString()));
        Assert.All(posts, p => Assert.Equal("left out", p.GetProperty("verdict").GetString()));
        Assert.Equal("@rep.example.com", posts[1].GetProperty("by").GetString());
        // The unmarked post is closest to the one the viewer marked, and then to the topic's line about sport.
        var closest = posts[1].GetProperty("closestNotBelonging").EnumerateArray().ToList();
        Assert.Equal($"https://bsky.app/profile/{Events.Rep}/post/s7-marked", closest[0].GetProperty("post").GetString());
        Assert.StartsWith("Sports:", closest[1].GetProperty("topicLine").GetString());
        // A post's own mark isn't among the examples it is read against.
        Assert.DoesNotContain(
            posts[0].GetProperty("closestNotBelonging").EnumerateArray(),
            n => n.GetProperty("post").GetString()?.EndsWith("s7-marked", StringComparison.Ordinal) == true);
        Assert.DoesNotContain("played", leftOut.GetRawText());
        Assert.Equal([$"https://bsky.app/profile/{Events.Rep}/post/s7-vote"], kept.GetProperty("posts").EnumerateArray().Select(p => p.GetProperty("url").GetString()));
        Assert.Equal(2, all.GetProperty("posts").GetArrayLength());
        _ = vote;

        var wrong = await CallRaw(client, "scored_posts", new { which = "some" });
        Assert.True(wrong.IsError);
    }

    [Fact]
    public async Task A_members_posts_are_always_in_whatever_they_score_and_their_marks_still_teach_the_scoring()
    {
        await using var client = await Connect();
        var added = await Call(client, "add_to_follow_list", new { accounts = new[] { "@rep.example.com" }, kind = "Member" });
        var match = await Posted("s9-match", Match, 1);
        await Score();

        Assert.Equal("member", added.GetProperty("accounts")[0].GetProperty("kind").GetString());
        Assert.False(added.GetProperty("accounts")[0].GetProperty("scored").GetBoolean());
        Assert.True((await Store.ScoresAsync([match], Ct)).Single().Score < 0);
        Assert.Empty(await Skeleton(NotFeed));
        Assert.Equal([match], await Skeleton(OurFeed));
        var listed = await Call(client, "scored_posts", new { which = "all" });
        Assert.Equal("always in", listed.GetProperty("posts")[0].GetProperty("verdict").GetString());
        Assert.Equal(0, (await Call(client, "feed_status")).GetProperty("scoring").GetProperty("wouldLeaveOut").GetInt64());

        // A mark on a member's post is an example like any other.
        await Signal(match, "requestLess");
        await Scorer.RefreshAsync(Ct);
        Assert.Equal([(match, false)], Scorer.Examples.Select(e => (e.PostUri, e.More)));

        var set = await Call(client, "set_account_kind", new { accounts = new[] { "rep.example.com", "@nobody.example.com" }, kind = "news" });
        Assert.Equal(["@rep.example.com"], set.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("handle").GetString()));
        Assert.True(set.GetProperty("accounts")[0].GetProperty("scored").GetBoolean());
        Assert.Equal(["nobody.example.com"], set.GetProperty("notFound").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal([match], await Skeleton(NotFeed));
        var list = await Call(client, "follow_list");
        Assert.Equal(1, list.GetProperty("byKind").GetProperty("news").GetInt32());

        var wrong = await CallRaw(client, "set_account_kind", new { accounts = new[] { "rep.example.com" }, kind = "senator" });
        Assert.True(wrong.IsError);
        Assert.Contains("organisation", Said(wrong));
    }

    [Fact]
    public async Task Setting_the_topic_scores_the_posts_again_and_is_kept()
    {
        await Follow();
        var match = await Posted("s8-match", Match, 1);
        await Score();
        Assert.True((await Store.ScoresAsync([match], Ct)).Single().Score < 0);

        await using var client = await Connect();
        var set = await Call(client, "set_feed_topic", new
        {
            belongs = new[] { " Games the teams and players played, and their scores. ", "" },
            doesNotBelong = new[] { "Bills, votes and hearings." },
            line = 0.05,
        });
        Assert.True(Scorer.Rescoring);
        while (await Scorer.RescoreSomeAsync(Ct))
        {
        }

        Assert.Equal(["Games the teams and players played, and their scores."], set.GetProperty("topic").GetProperty("belongs").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal(0.05, set.GetProperty("line").GetDouble());
        Assert.True((await Store.ScoresAsync([match], Ct)).Single().Score > 0.05f);
        // Read back from where it is kept, as after a restart.
        await Scorer.RefreshAsync(Ct);
        Assert.Equal(0.05f, Scorer.Line);
        Assert.Equal(["Bills, votes and hearings."], Scorer.Topic!.Less.Select(l => l.Text));
    }

    [Fact]
    public async Task A_topic_needs_sentences_on_both_sides_and_a_line_between_minus_one_and_one_and_a_reader_cant_set_it()
    {
        await using var client = await Connect();
        await using var reader = await Connect("Social.Read");

        var none = await CallRaw(client, "set_feed_topic", new { belongs = Array.Empty<string>(), doesNotBelong = new[] { "Sports." } });
        var far = await CallRaw(client, "set_feed_topic", new { belongs = new[] { "Congress." }, doesNotBelong = new[] { "Sports." }, line = 2 });

        Assert.True(none.IsError);
        Assert.Contains("1 to 12", Said(none));
        Assert.True(far.IsError);
        Assert.DoesNotContain((await reader.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name), n => n == "set_feed_topic");
        Assert.Contains((await reader.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name), n => n == "scored_posts");
    }

    [Fact]
    public async Task Euthyna_Not_is_published_as_its_own_record_beside_the_feed()
    {
        await using var client = await Connect();

        var published = await Call(client, "publish_feed", new { name = "Euthyna Not", description = "Made up for a test.", feed = "not" });

        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/feed/euthyna-not", published.GetProperty("url").GetString());
        Assert.Equal(NotFeed, published.GetProperty("uri").GetString());
        var record = shared.World.BlueskyPut[("app.bsky.feed.generator", "euthyna-not")];
        Assert.Equal("Euthyna Not", record["displayName"]!.GetValue<string>());
        Assert.True(record["acceptsInteractions"]!.GetValue<bool>());
        var status = await Call(client, "feed_status");
        Assert.True(status.GetProperty("notFeed").GetProperty("published").GetBoolean());
        Assert.Equal("Euthyna Not", status.GetProperty("notFeed").GetProperty("name").GetString());

        var wrong = await CallRaw(client, "publish_feed", new { name = "Euthyna", description = "Made up for a test.", feed = "other" });
        Assert.True(wrong.IsError);
    }
}

/// <summary>A copy of the service with no embedding model, as on a laptop.</summary>
public sealed class ScoringWithoutAModelTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nothing_is_scored_and_the_tools_say_so()
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", "Social.Read,Social.Posts.Write");
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true),
            cancellationToken: Ct);

        var status = await client.CallToolAsync("feed_status", cancellationToken: Ct);
        var scored = await client.CallToolAsync("scored_posts", cancellationToken: Ct);
        var topic = await client.CallToolAsync(
            "set_feed_topic", new Dictionary<string, object?> { ["belongs"] = new[] { "Congress." }, ["doesNotBelong"] = new[] { "Sports." } },
            cancellationToken: Ct);

        Assert.False(status.StructuredContent!.Value.GetProperty("scoring").GetProperty("ready").GetBoolean());
        Assert.True(scored.IsError);
        Assert.True(topic.IsError);
        Assert.Contains("no embedding model", string.Concat(topic.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }
}
