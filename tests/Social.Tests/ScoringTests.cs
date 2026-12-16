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

/// <summary>Scoring posts against channels. Every post is made up.</summary>
public sealed class ScorerTests
{
    private const string Agenda = "agenda";
    private const string Vote = "Senators and representatives cast votes on bills after hearings in committees";
    private const string Match = "The teams played two games and the players kept the scores close";
    private const string LikeVote = "Senators cast votes on bills in committees today";
    private const string NearVote = "Senators cast lots about weather tomorrow morning";
    private const string Weather = "Weather tomorrow morning looks sunny";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ListeningOptions options = new();
    private readonly InMemoryListeningStore store = new();
    private readonly Scorer scorer;

    public ScorerTests() => scorer = new Scorer(store, new WordsEmbedder(), Options.Create(options));

    /// <summary>The test's channel. A post needs a closeness of 0.4: LikeVote has 0.77 and NearVote 0.36, just short.</summary>
    private Task<Channel> Define(string[]? belongs = null, string[]? doesNotBelong = null) =>
        scorer.SetChannelAsync(Agenda, "Agenda", belongs ?? [Vote], doesNotBelong ?? [Match], 0f, 0.4f, Ct);

    private static string Uri(string rkey) => Events.PostUri(Events.Reporter, rkey);

    private async Task<string> Scored(string rkey, string words, int minute = 1)
    {
        Assert.True(scorer.Ask(new ToScore(Uri(rkey), Events.Reporter, Events.Us(15, minute), GateReasons.Publisher, words)));
        await scorer.ScoreWaitingAsync(50, TimeSpan.FromSeconds(1), Ct);
        return Uri(rkey);
    }

    private async Task<string[]> Page(ChannelView view) =>
        [.. (await store.PageAsync(Agenda, view, scorer.Channels[Agenda].Bar(scorer.Margin), false, 50, null, null, Ct)).Select(p => p.PostUri)];

    private async Task Settle()
    {
        await scorer.RefreshAsync(Ct);
        while (await scorer.RescoreSomeAsync(Ct))
        {
        }
    }

    private Task Mark(string post, string mark, int second) =>
        store.MarkAsync(new ChannelMark(Agenda, post, mark, "entra:someone", new DateTimeOffset(2026, 12, 12, 16, 0, second, TimeSpan.Zero)), Ct);

    [Fact]
    public async Task With_no_channel_kept_the_first_is_the_legislative_agenda()
    {
        Assert.Empty(scorer.Channels);

        await scorer.RefreshAsync(Ct);

        var channel = Assert.Single(scorer.Channels.Values);
        Assert.Equal(("legislative-agenda", "Legislative agenda", 0f, 0.3f), (channel.Key, channel.Name, channel.Line, channel.MinCloseness));
        Assert.Equal(6, channel.Belongs.Count);
        Assert.Equal(6, channel.DoesNotBelong.Count);
        Assert.All(channel.Belongs.Concat(channel.DoesNotBelong), line => Assert.NotEmpty(line.Vector));
        // It is kept, so the next reading finds it and makes no other.
        await new Scorer(store, new WordsEmbedder(), Options.Create(options)).RefreshAsync(Ct);
        Assert.Single(await store.ChannelsAsync(Ct));
    }

    [Fact]
    public async Task A_post_close_to_what_belongs_is_in_the_channel_one_just_short_is_beside_it_and_the_rest_arent_kept()
    {
        await Define();

        var like = await Scored("like", LikeVote, 1);
        var near = await Scored("near", NearVote, 2);
        await Scored("weather", Weather, 3);
        await Scored("match", Match, 4);

        Assert.Equal([like], await Page(ChannelView.In));
        Assert.Equal([near], await Page(ChannelView.Outside));
        Assert.Null(await store.VectorAsync(Uri("weather"), Ct));
        Assert.Null(await store.VectorAsync(Uri("match"), Ct));
        var kept = (await store.PostAsync(Agenda, like, Ct))!;
        Assert.Equal((Events.Reporter, GateReasons.Publisher), (kept.AuthorDid, kept.Why));
        Assert.True(kept.Closeness > 0.6f && kept.Score == kept.Closeness);
        Assert.Equal(new ScoringCounts(4, 2, 0, 0), scorer.Counts);
    }

    [Fact]
    public async Task A_post_is_scored_for_every_channel_and_kept_where_it_comes_near()
    {
        await Define();
        await scorer.SetChannelAsync("sport", "Sport", [Match], [Vote], 0f, 0.4f, Ct);

        var like = await Scored("like", LikeVote, 1);
        var match = await Scored("match", Match, 2);

        Assert.Equal([like], await Page(ChannelView.In));
        Assert.NotNull(await store.PostAsync("sport", match, Ct));
        Assert.Null(await store.PostAsync("sport", like, Ct));
        Assert.Null(await store.PostAsync(Agenda, match, Ct));
    }

    [Fact]
    public async Task A_post_marked_as_not_belonging_takes_the_posts_like_it_out_and_one_marked_as_belonging_brings_its_kind_in()
    {
        // With no sentence of what doesn't belong, the marks are the only examples of it.
        await Define(doesNotBelong: []);
        var first = await Scored("first", LikeVote, 1);
        var same = await Scored("same", LikeVote + " again", 2);
        var near = await Scored("near", NearVote, 3);
        Assert.Equal([same, first], await Page(ChannelView.In));
        Assert.Null(await store.VectorAsync(await Scored("showers", NearVote + " showers", 4), Ct));

        await Mark(first, Marks.Less, 1);
        await Mark(same, Marks.Less, 2);
        await Mark(near, Marks.More, 3);
        scorer.RescoreFromStart(Agenda);
        Assert.True(scorer.Rescoring(Agenda));
        await Settle();

        // Each of the two is now the nearest example of what doesn't belong to the other.
        Assert.Empty(await Page(ChannelView.In));
        Assert.False(scorer.Rescoring(Agenda));
        Assert.Equal(3, scorer.Examples.Count);
        // A new post like the two marked Less comes nowhere near, and one like the post marked More is in.
        Assert.Null(await store.VectorAsync(await Scored("third", LikeVote + " once more", 5), Ct));
        var showers = await Scored("showers-again", NearVote + " showers", 6);
        Assert.Equal([showers], await Page(ChannelView.In));
        Assert.Equal(near, scorer.Judge(scorer.Channels[Agenda], (await store.VectorAsync(showers, Ct))!).Belongs[0].PostUri);
    }

    [Fact]
    public async Task Agreement_scores_each_marked_post_as_if_its_own_mark_hadnt_been_made()
    {
        await Define(doesNotBelong: []);
        var first = await Scored("first", LikeVote, 1);
        var same = await Scored("same", LikeVote + " again", 2);
        var near = await Scored("near", NearVote, 3);

        await Mark(first, Marks.Less, 1);
        await scorer.RefreshAsync(Ct);
        // Alone, the mark isn't one the scoring would have made: without it the post is in.
        Assert.Equal(new Agreement(1, 0, 0, 0), scorer.Agreement(scorer.Channels[Agenda]));

        await Mark(same, Marks.Less, 2);
        await Mark(near, Marks.More, 3);
        await scorer.RefreshAsync(Ct);

        // Each Less is left out by the other; the More is just short without its own mark.
        Assert.Equal(new Agreement(2, 2, 1, 0), scorer.Agreement(scorer.Channels[Agenda]));
    }

    [Fact]
    public async Task Changing_a_channels_sentences_scores_its_kept_posts_again()
    {
        await Define();
        var like = await Scored("like", LikeVote, 1);

        var set = await Define(belongs: [Match], doesNotBelong: [Vote]);
        Assert.True(scorer.Rescoring(Agenda));
        await Settle();

        Assert.Equal(Match, Assert.Single(set.Belongs).Text);
        Assert.Empty(await Page(ChannelView.In));
        Assert.True((await store.PostAsync(Agenda, like, Ct))!.Score < 0);
        // What was set is what the next copy of the service reads.
        var again = new Scorer(store, new WordsEmbedder(), Options.Create(options));
        await again.RefreshAsync(Ct);
        Assert.Equal((Match, 0.4f), (again.Channels[Agenda].Belongs[0].Text, again.Channels[Agenda].MinCloseness));
    }

    [Fact]
    public async Task More_posts_than_the_queue_holds_are_passed_over_and_counted()
    {
        options.ScoringQueue = 2;
        await Define();

        Assert.True(scorer.Ask(new ToScore(Uri("a"), Events.Reporter, 1, GateReasons.Draw, LikeVote)));
        Assert.True(scorer.Ask(new ToScore(Uri("b"), Events.Reporter, 2, GateReasons.Draw, LikeVote)));
        Assert.False(scorer.Ask(new ToScore(Uri("c"), Events.Reporter, 3, GateReasons.Draw, LikeVote)));

        Assert.Equal(new ScoringCounts(0, 0, 1, 2), scorer.Counts);
        Assert.Equal(2, await scorer.ScoreWaitingAsync(50, TimeSpan.FromSeconds(1), Ct));
        Assert.Equal(new ScoringCounts(2, 2, 1, 0), scorer.Counts);
        Assert.Equal(0, await scorer.ScoreWaitingAsync(50, TimeSpan.FromMilliseconds(20), Ct));
    }
}

/// <summary>What <c>listening_status</c> tells an agent.</summary>
public sealed class ListeningStatusTests : IClassFixture<McpEndpointTests.Factory>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> factory;

    public ListeningStatusTests(McpEndpointTests.Factory shared) =>
        factory = shared.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmbedder, WordsEmbedder>()));

    public void Dispose() => factory.Dispose();

    private async Task<McpClient> Connect(string roles)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    [Fact]
    public async Task It_gives_the_reader_the_gate_the_scoring_and_each_channel_with_its_sentences_and_counts()
    {
        var scorer = factory.Services.GetRequiredService<Scorer>();
        const string vote = "Senators and representatives cast votes on bills after hearings in committees";
        var agenda = await scorer.SetChannelAsync("agenda", "Agenda", [vote], ["The teams played two games"], 0f, 0.4f, Ct);
        var tallies = factory.Services.GetRequiredService<Tallies>();
        tallies.Posted(Events.Reporter, Events.Us(15, 0), true, "news.example.com");
        factory.Services.GetRequiredService<ListeningStatus>().SentBecause(GateReasons.Publisher);
        scorer.Ask(new ToScore(Events.PostUri(Events.Reporter, "s1"), Events.Reporter, Events.Us(15, 1), GateReasons.Publisher, agenda.Belongs[0].Text));
        await scorer.ScoreWaitingAsync(50, TimeSpan.FromSeconds(1), Ct);
        await using var client = await Connect("Social.Read");

        var result = await client.CallToolAsync("listening_status", cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        var status = result.StructuredContent!.Value;
        Assert.False(status.GetProperty("reader").GetProperty("enabled").GetBoolean());
        Assert.Equal(1, status.GetProperty("gate").GetProperty("accounts").GetInt32());
        Assert.Equal(1, status.GetProperty("gate").GetProperty("fromPublishers").GetInt64());
        Assert.True(status.GetProperty("scoring").GetProperty("ready").GetBoolean());
        Assert.Equal((1, 1), (status.GetProperty("scoring").GetProperty("scored").GetInt64(), status.GetProperty("scoring").GetProperty("kept").GetInt64()));
        var channel = Assert.Single(status.GetProperty("channels").EnumerateArray());
        Assert.Equal(("agenda", "Agenda"), (channel.GetProperty("key").GetString(), channel.GetProperty("name").GetString()));
        Assert.Equal(agenda.Belongs[0].Text, channel.GetProperty("belongs")[0].GetString());
        Assert.Equal(1, channel.GetProperty("doesNotBelong").GetArrayLength());
        Assert.Equal(0.4, channel.GetProperty("minCloseness").GetDouble());
        Assert.Equal((1, 0), (channel.GetProperty("posts").GetInt64(), channel.GetProperty("justOutside").GetInt64()));
        Assert.Equal(0, channel.GetProperty("agreement").GetProperty("markedLess").GetInt32());
        Assert.Contains("switched off", status.GetProperty("next").GetString());
        // Nothing of a post is in the answer.
        Assert.DoesNotContain("s1", status.GetRawText());
    }

    [Fact]
    public async Task The_tools_that_kept_the_feed_are_gone()
    {
        await using var client = await Connect("Social.Read,Social.Posts.Write");

        var tools = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToList();

        Assert.Contains("listening_status", tools);
        Assert.DoesNotContain(tools, t => t.Contains("feed") || t.Contains("follow_list") || t is "scored_posts" or "set_account_kind");
    }
}

/// <summary>Taking the feeds that were here off our Bluesky account.</summary>
public sealed class RetiredFeedsTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RetiredFeeds Service(bool enabled, params string[] keys) => new(
        factory.Services.GetRequiredService<Social.Posting.Platforms.Bluesky>(),
        Options.Create(new ListeningOptions { Enabled = enabled, RetiredFeeds = keys }),
        factory.Services.GetRequiredService<IOptions<Social.Posting.PostingOptions>>(),
        NullLogger<RetiredFeeds>.Instance);

    [Fact]
    public async Task Each_retired_feeds_record_is_deleted_from_our_account_at_start_and_nothing_else()
    {
        factory.World.BlueskyDeleted.Clear();
        using var service = Service(enabled: true, "euthyna", "euthyna-not");

        await service.StartAsync(Ct);
        await service.ExecuteTask!.WaitAsync(Ct);

        Assert.Equal(
            [("did:plc:7zuwz6y53rxw5g3bm7qo4sgt", "app.bsky.feed.generator", "euthyna"), ("did:plc:7zuwz6y53rxw5g3bm7qo4sgt", "app.bsky.feed.generator", "euthyna-not")],
            factory.World.BlueskyDeleted);
    }

    [Fact]
    public async Task Nothing_is_deleted_where_listening_is_off_or_no_feed_is_named()
    {
        factory.World.BlueskyDeleted.Clear();
        using var off = Service(enabled: false, "euthyna");
        using var none = Service(enabled: true);

        await off.StartAsync(Ct);
        await none.StartAsync(Ct);
        await Task.WhenAll(off.ExecuteTask!, none.ExecuteTask!).WaitAsync(Ct);

        Assert.Empty(factory.World.BlueskyDeleted);
    }
}

public sealed class ScoringWithoutAModelTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nothing_is_scored_no_channel_is_made_and_the_tool_says_so()
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", "Social.Read");
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true),
            cancellationToken: Ct);

        var status = (await client.CallToolAsync("listening_status", cancellationToken: Ct)).StructuredContent!.Value;

        Assert.False(status.GetProperty("scoring").GetProperty("ready").GetBoolean());
        Assert.Empty(status.GetProperty("channels").EnumerateArray());
        Assert.False(factory.Services.GetRequiredService<Scorer>().Ask(new ToScore("at://did:plc:a/app.bsky.feed.post/k", "did:plc:a", 1, GateReasons.Draw, "Words")));
    }
}
