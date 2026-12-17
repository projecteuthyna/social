using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>Made-up events in the shape Jetstream sends them.</summary>
public static class Events
{
    public const string Rep = "did:plc:rep";
    public const string Reporter = "did:plc:reporter";
    public const string Stranger = "did:plc:stranger";

    /// <param name="langs">The post's language tags. Null for a post with none.</param>
    /// <param name="link">The address its link card goes to.</param>
    /// <param name="quote">The address of the post it quotes.</param>
    public static byte[] Post(
        string did, string rkey, long us, string? replyTo = null, string[]? langs = null, string text = "A made-up post.",
        string? link = null, string? quote = null)
    {
        var record = new JsonObject
        {
            ["$type"] = "app.bsky.feed.post",
            ["createdAt"] = "2026-12-12T15:00:00.000Z",
            ["text"] = text,
        };
        if (langs is not null)
        {
            record["langs"] = new JsonArray([.. langs.Select(l => (JsonNode)l)]);
        }
        if (replyTo is not null)
        {
            record["reply"] = new JsonObject
            {
                ["parent"] = new JsonObject { ["cid"] = "c", ["uri"] = replyTo },
                ["root"] = new JsonObject { ["cid"] = "c", ["uri"] = replyTo },
            };
        }
        var card = link is null ? null : new JsonObject { ["uri"] = link, ["title"] = "The card's title", ["description"] = "The card's description" };
        var quoted = quote is null ? null : new JsonObject { ["cid"] = "c", ["uri"] = quote };
        if (card is not null && quoted is not null)
        {
            record["embed"] = new JsonObject
            {
                ["$type"] = "app.bsky.embed.recordWithMedia",
                ["record"] = new JsonObject { ["record"] = quoted },
                ["media"] = new JsonObject { ["$type"] = "app.bsky.embed.external", ["external"] = card },
            };
        }
        else if (card is not null)
        {
            record["embed"] = new JsonObject { ["$type"] = "app.bsky.embed.external", ["external"] = card };
        }
        else if (quoted is not null)
        {
            record["embed"] = new JsonObject { ["$type"] = "app.bsky.embed.record", ["record"] = quoted };
        }
        return Commit(did, us, "create", StreamEvent.Post, rkey, record);
    }

    public static byte[] Repost(string did, string rkey, long us, string of) =>
        Commit(did, us, "create", StreamEvent.Repost, rkey, new JsonObject
        {
            ["$type"] = "app.bsky.feed.repost",
            ["createdAt"] = "2026-12-12T15:00:00.000Z",
            ["subject"] = new JsonObject { ["cid"] = "c", ["uri"] = of },
        });

    private static byte[] Commit(string did, long us, string operation, string collection, string rkey, JsonObject? record)
    {
        var commit = new JsonObject { ["rev"] = "r", ["operation"] = operation, ["collection"] = collection, ["rkey"] = rkey };
        if (record is not null)
        {
            commit["record"] = record;
            commit["cid"] = "c";
        }
        return Encoding.UTF8.GetBytes(
            new JsonObject { ["did"] = did, ["time_us"] = us, ["kind"] = "commit", ["commit"] = commit }.ToJsonString());
    }

    public static string PostUri(string did, string rkey) => $"at://{did}/app.bsky.feed.post/{rkey}";

    /// <summary>A time in Jetstream's microseconds.</summary>
    public static long Us(int hour, int minute, int second = 0) =>
        new DateTimeOffset(2026, 12, 12, hour, minute, second, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;
}

/// <summary>Keeps what the archive writes, and can be made to fail.</summary>
public sealed class KeptArchive : IArchiveStore
{
    public Dictionary<string, byte[]> Files { get; } = [];
    public bool Failing { get; set; }

    public Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken)
    {
        if (Failing)
        {
            throw new IOException("Storage is down.");
        }
        Files[name] = gzip.ToArray();
        return Task.CompletedTask;
    }

    public string[] Lines(string name)
    {
        using var gzip = new GZipStream(new MemoryStream(Files[name]), CompressionMode.Decompress);
        return new StreamReader(gzip).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}

public sealed class MovingTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class StreamEventTests
{
    [Fact]
    public void Reads_a_post_with_its_words_and_the_site_its_link_goes_to()
    {
        Assert.True(StreamEvent.TryRead(
            Events.Post(Events.Rep, "p1", 10, text: "A made-up headline", link: "https://WWW.News.Example.com/a/story"), out var post));

        Assert.Equal((Events.Rep, 10L, true, false), (post.Did, post.TimeUs, post.IsPost, post.IsReply));
        Assert.Equal(Events.PostUri(Events.Rep, "p1"), post.Uri);
        Assert.Equal("news.example.com", post.LinkHost);
        Assert.Equal("A made-up headline\nThe card's title\nThe card's description", post.Words);
        Assert.Empty(post.RespondsTo);
    }

    [Fact]
    public void A_link_in_a_posts_words_counts_when_it_has_no_card_and_pictures_are_read_by_their_descriptions()
    {
        var json = Encoding.UTF8.GetBytes(
            """
            {"did":"did:plc:rep","time_us":5,"kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.post","rkey":"k","record":{
              "text":"Read this",
              "facets":[{"features":[{"$type":"app.bsky.richtext.facet#mention","did":"did:plc:x"}]},
                        {"features":[{"$type":"app.bsky.richtext.facet#link","uri":"https://blog.example.org/post"}]}],
              "embed":{"$type":"app.bsky.embed.images","images":[{"alt":"A made-up chart"},{"alt":""}]}}}}
            """);

        Assert.True(StreamEvent.TryRead(json, out var post));

        Assert.Equal("blog.example.org", post.LinkHost);
        Assert.Equal("Read this\nA made-up chart", post.Words);
    }

    [Fact]
    public void A_reply_a_quote_and_a_repost_answer_another_account_and_never_the_authors_own()
    {
        var theirs = Events.PostUri(Events.Stranger, "x");
        var own = Events.PostUri(Events.Rep, "mine");

        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p2", 11, replyTo: theirs), out var reply));
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p3", 12, replyTo: own), out var thread));
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p4", 13, quote: theirs), out var quote));
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p5", 14, quote: theirs, link: "https://news.example.com/a"), out var both));
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p6", 15, replyTo: theirs, quote: Events.PostUri(Events.Reporter, "y")), out var two));
        Assert.True(StreamEvent.TryRead(Events.Repost(Events.Rep, "r1", 16, theirs), out var repost));
        Assert.True(StreamEvent.TryRead(Events.Repost(Events.Rep, "r2", 17, own), out var ownRepost));

        Assert.True(reply.IsReply);
        Assert.Equal([Events.Stranger], reply.RespondsTo);
        // A reply to the author's own post carries a thread on.
        Assert.False(thread.IsReply);
        Assert.Empty(thread.RespondsTo);
        Assert.False(quote.IsReply);
        Assert.Equal([Events.Stranger], quote.RespondsTo);
        Assert.Equal([Events.Stranger], both.RespondsTo);
        Assert.Equal("news.example.com", both.LinkHost);
        Assert.Equal([Events.Stranger, Events.Reporter], two.RespondsTo);
        Assert.False(repost.IsPost);
        Assert.Equal([Events.Stranger], repost.RespondsTo);
        Assert.Empty(ownRepost.RespondsTo);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "en" }, true)]
    [InlineData(new[] { "en-US" }, true)]
    [InlineData(new[] { "EN-gb" }, true)]
    [InlineData(new[] { "ja", "en" }, true)]
    [InlineData(new[] { "" }, true)]
    [InlineData(new[] { "ja" }, false)]
    [InlineData(new[] { "es", "pt-BR" }, false)]
    [InlineData(new[] { "eo" }, false)]
    [InlineData(new[] { "enm" }, false)]
    public void A_post_is_for_the_archive_when_it_is_tagged_English_or_has_no_language_tag(string[]? langs, bool forArchive)
    {
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p1", 10, langs: langs), out var post));
        Assert.Equal(forArchive, post.ForArchive);
    }

    [Fact]
    public void A_repost_is_never_for_the_archive()
    {
        Assert.True(StreamEvent.TryRead(Events.Repost(Events.Rep, "r1", 12, Events.PostUri(Events.Stranger, "x")), out var repost));
        Assert.False(repost.ForArchive);
    }

    [Theory]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"identity","identity":{}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.like","rkey":"k","record":{}}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"update","collection":"app.bsky.feed.post","rkey":"k","record":{}}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"delete","collection":"app.bsky.feed.post","rkey":"k"}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.repost","rkey":"k","record":{"subject":{"uri":"https://example.com"}}}}""")]
    [InlineData("""{"did":"did:plc:a","kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.post","rkey":"k","record":{}}}""")]
    [InlineData("not json")]
    public void Passes_over_what_it_doesnt_act_on(string json) =>
        Assert.False(StreamEvent.TryRead(Encoding.UTF8.GetBytes(json), out _));
}

public sealed class ArchiveWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly KeptArchive kept = new();
    private readonly MovingTime time = new(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));

    private ArchiveWriter Writer(Action<ListeningOptions>? change = null)
    {
        var options = new ListeningOptions();
        change?.Invoke(options);
        return new ArchiveWriter(kept, Options.Create(options), time);
    }

    [Fact]
    public async Task A_file_is_the_posts_as_they_came_one_to_a_line_named_for_its_hour_and_first_post()
    {
        var writer = Writer();
        var first = Events.Post(Events.Rep, "p1", Events.Us(15, 4));
        var second = Events.Post(Events.Stranger, "p2", Events.Us(15, 5));
        writer.Add(first, Events.Us(15, 4));
        writer.Add(second, Events.Us(15, 5));
        writer.Close();

        var file = Assert.Single(await writer.WriteClosedAsync(Ct));

        Assert.Equal($"posts/2026/12/12/15/{Events.Us(15, 4)}.jsonl.gz", file.Name);
        Assert.Equal((2, Events.Us(15, 5)), (file.Posts, file.ThroughUs));
        Assert.Equal([Encoding.UTF8.GetString(first), Encoding.UTF8.GetString(second)], kept.Lines(file.Name));
    }

    [Fact]
    public async Task A_post_from_the_next_hour_starts_a_new_file()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 59)), Events.Us(15, 59));
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(16, 0)), Events.Us(16, 0));
        writer.Close();

        var files = await writer.WriteClosedAsync(Ct);

        Assert.Equal(
            [$"posts/2026/12/12/15/{Events.Us(15, 59)}.jsonl.gz", $"posts/2026/12/12/16/{Events.Us(16, 0)}.jsonl.gz"],
            files.Select(f => f.Name));
    }

    [Fact]
    public async Task A_file_closes_when_it_is_old_enough_or_full()
    {
        var writer = Writer(o => o.ArchiveFileBytes = 500);
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.CloseIfDue();
        Assert.False(writer.HasClosedFiles);

        time.Now += TimeSpan.FromMinutes(5);
        writer.CloseIfDue();
        Assert.True(writer.HasClosedFiles);

        // Two posts are past 500 bytes, so the third finds the file full.
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(15, 2)), Events.Us(15, 2));
        writer.Add(Events.Post(Events.Rep, "p3", Events.Us(15, 3)), Events.Us(15, 3));
        writer.Add(Events.Post(Events.Rep, "p4", Events.Us(15, 4)), Events.Us(15, 4));
        writer.Close();

        Assert.Equal([1, 2, 1], (await writer.WriteClosedAsync(Ct)).Select(f => f.Posts));
    }

    [Fact]
    public async Task A_file_storage_refuses_is_kept_and_tried_again()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.Close();
        kept.Failing = true;

        await Assert.ThrowsAsync<IOException>(() => writer.WriteClosedAsync(Ct));
        Assert.True(writer.HasClosedFiles);

        kept.Failing = false;
        Assert.Single(await writer.WriteClosedAsync(Ct));
        Assert.False(writer.HasClosedFiles);
    }

    [Fact]
    public async Task Discarding_forgets_what_is_held()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.Close();
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(15, 2)), Events.Us(15, 2));

        writer.Discard();
        writer.Close();

        Assert.Empty(await writer.WriteClosedAsync(Ct));
    }
}

/// <summary>The counts kept for each account, and what they say of whose posts to score. Every account is made up.</summary>
public sealed class TalliesTests
{
    private const long Day = 86_400_000_000;
    private const string News = "news.example.com";
    private static readonly long Start = Events.Us(15, 0);

    private readonly ListeningOptions options = new();

    private Tallies Counting() => new(Options.Create(options));

    private static void Post(Tallies tallies, string did, int times, bool original = true, string? site = News, long at = 0)
    {
        for (var i = 0; i < times; i++)
        {
            tallies.Posted(did, (at == 0 ? Start : at) + i, original, site);
        }
    }

    [Fact]
    public void An_account_that_posts_its_own_posts_with_links_to_one_site_posts_like_a_publisher()
    {
        var tallies = Counting();

        Post(tallies, Events.Reporter, 9);
        Assert.Null(tallies.Why(tallies.Of(Events.Reporter, Start + 9)!.Value));

        Post(tallies, Events.Reporter, 1, at: Start + 9);
        var tally = tallies.Of(Events.Reporter, Start + 10)!.Value;

        Assert.Equal(GateReasons.Publisher, tallies.Why(tally));
        Assert.Equal((10, 10, 10, News, 1.0), (tally.Posts, tally.Originals, tally.Linked, tally.Site, tally.OneSite));
    }

    [Fact]
    public void Replying_linking_rarely_or_linking_all_over_is_not_posting_like_a_publisher()
    {
        var tallies = Counting();

        Post(tallies, "did:plc:replies", 20, original: false);
        Post(tallies, "did:plc:nolinks", 20, site: null);
        for (var i = 0; i < 20; i++)
        {
            tallies.Posted("did:plc:manysites", Start + i, true, $"site{i}.example.com");
        }
        // Three links in four to its own site, the rest elsewhere: still a publisher.
        for (var i = 0; i < 20; i++)
        {
            tallies.Posted("did:plc:mostlyone", Start + i, true, i % 4 == 3 ? $"site{i}.example.com" : News);
        }

        Assert.Null(tallies.Why(tallies.Of("did:plc:replies", Start + 20)!.Value));
        Assert.Null(tallies.Why(tallies.Of("did:plc:nolinks", Start + 20)!.Value));
        Assert.Null(tallies.Why(tallies.Of("did:plc:manysites", Start + 20)!.Value));
        var mostly = tallies.Of("did:plc:mostlyone", Start + 20)!.Value;
        Assert.Equal((News, GateReasons.Publisher), (mostly.Site, tallies.Why(mostly)));
        Assert.Equal(0.75, mostly.OneSite, 2);
    }

    [Fact]
    public void An_account_whose_posts_draw_many_responses_a_day_draws_attention()
    {
        var tallies = Counting();
        for (var i = 0; i < 24; i++)
        {
            tallies.Responded(Events.Rep, Start + i);
        }
        Assert.Null(tallies.Why(tallies.Of(Events.Rep, Start + 24)!.Value));

        tallies.Responded(Events.Rep, Start + 24);

        var tally = tallies.Of(Events.Rep, Start + 25)!.Value;
        Assert.Equal(GateReasons.Attention, tallies.Why(tally));
        Assert.Equal(25, tallies.ResponsesADay(tally), 1);
    }

    [Fact]
    public void Responses_a_day_is_a_rate_however_long_the_counting_has_run()
    {
        var tallies = Counting();
        // Ten responses a day for sixty days: the count settles near ten times a fixed number of days.
        for (var day = 0; day < 60; day++)
        {
            for (var i = 0; i < 10; i++)
            {
                tallies.Responded(Events.Rep, Start + day * Day + i);
            }
        }

        var tally = tallies.Of(Events.Rep, Start + 60 * Day)!.Value;

        Assert.Equal(10, tallies.ResponsesADay(tally), 0);
        Assert.Null(tallies.Why(tally));
    }

    [Fact]
    public void Counts_fade_by_half_each_half_life_so_an_account_that_stops_stops_counting()
    {
        var tallies = Counting();
        Post(tallies, Events.Reporter, 12);

        var later = tallies.Of(Events.Reporter, Start + 14 * Day)!.Value;

        Assert.Equal(6, later.Posts, 1);
        Assert.Equal(1.0, later.OneSite, 2);
        Assert.Null(tallies.Why(later));
        Assert.Null(tallies.Of("did:plc:nobody", Start));
    }

    [Fact]
    public void The_draw_takes_about_one_post_in_fifty_and_always_the_same_ones()
    {
        var tallies = Counting();
        var uris = Enumerable.Range(0, 20_000).Select(i => Events.PostUri(Events.Stranger, $"k{i}")).ToList();

        var drawn = uris.Where(tallies.Drawn).ToList();

        Assert.InRange(drawn.Count, 300, 500);
        Assert.Equal(drawn, uris.Where(Counting().Drawn));
        options.Gate.DrawOneIn = 0;
        Assert.DoesNotContain(uris, tallies.Drawn);
    }

    [Fact]
    public void What_changed_is_handed_over_once_and_put_back_when_it_couldnt_be_saved()
    {
        var tallies = Counting();
        Post(tallies, Events.Reporter, 3);
        tallies.Responded("did:web:example.com", Start + 5);

        var first = tallies.TakeChanges(Start + 10);

        Assert.Equal([Events.Reporter, "did:web:example.com"], first.Changed.Select(c => c.Did).Order());
        Assert.Equal(3, first.Changed.Single(c => c.Did == Events.Reporter).Tally.Posts);
        Assert.Empty(first.Forgotten);
        Assert.Empty(tallies.TakeChanges(Start + 11).Changed);

        tallies.PutBack(first);
        Assert.Equal(2, tallies.TakeChanges(Start + 12).Changed.Count);
        Assert.Equal((2, Start, Start + 5), (tallies.Count, tallies.SinceUs, tallies.ThroughUs));
    }

    [Fact]
    public void An_account_gone_quiet_with_little_to_its_name_is_forgotten_and_one_with_more_is_kept()
    {
        var tallies = Counting();
        Post(tallies, Events.Stranger, 1, site: null);
        Post(tallies, Events.Reporter, 12);
        tallies.TakeChanges(Start + 100);

        Assert.Empty(tallies.TakeChanges(Start + Day).Forgotten);
        var later = tallies.TakeChanges(Start + 3 * Day);

        Assert.Equal([Events.Stranger], later.Forgotten);
        Assert.Empty(later.Changed);
        Assert.Equal(1, tallies.Count);
        Assert.Null(tallies.Of(Events.Stranger, Start + 3 * Day));
    }

    [Fact]
    public void Counting_starts_again_from_what_was_saved()
    {
        var before = Counting();
        Post(before, Events.Reporter, 10);
        var saved = before.TakeChanges(Start + 10);

        var after = Counting();
        after.Load(saved.Changed, before.SinceUs, before.ThroughUs);

        Assert.Equal((1, Start, Start + 9), (after.Count, after.SinceUs, after.ThroughUs));
        Assert.Equal(GateReasons.Publisher, after.Why(after.Of(Events.Reporter, Start + 10)!.Value));
        Assert.Empty(after.TakeChanges(Start + 11).Changed);
    }

    [Theory]
    [InlineData("did:plc:7zuwz6y53rxw5g3bm7qo4sgt")]
    [InlineData("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("did:plc:777777777777777777777777")]
    public void A_plc_account_is_kept_as_a_number_that_gives_its_name_back(string did)
    {
        Assert.True(AccountKey.TryPlc(did, out var key));
        Assert.Equal(did, AccountKey.Did(key));
    }

    [Theory]
    [InlineData("did:web:example.com")]
    [InlineData("did:plc:short")]
    [InlineData("did:plc:7zuwz6y53rxw5g3bm7qo4sg1")]
    [InlineData("did:plc:7ZUWZ6Y53RXW5G3BM7QO4SGT")]
    public void Any_other_account_is_kept_by_its_name(string did) => Assert.False(AccountKey.TryPlc(did, out _));
}

/// <summary>What the listener does with each event: the archive, the tallies, and what is sent to be scored.</summary>
public sealed class ListenerTests
{
    private const string Words = "A made-up post that says enough for the scoring to read it.";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly ListeningOptions options = new();
    private readonly InMemoryListeningStore store = new();
    private readonly KeptArchive kept = new();
    private readonly ListeningStatus status = new();
    private readonly ArchiveWriter writer;
    private readonly Tallies tallies;
    private readonly Scorer scorer;
    private readonly Listener listener;

    public ListenerTests()
    {
        // Nothing is drawn at random unless a test says so.
        options.Gate.DrawOneIn = 0;
        var given = Options.Create(options);
        writer = new ArchiveWriter(kept, given, TimeProvider.System);
        tallies = new Tallies(given);
        scorer = new Scorer(store, new WordsEmbedder(), given);
        listener = new Listener(tallies, scorer, writer, status, given);
    }

    private async Task<string[]> Archived()
    {
        writer.Close();
        return [.. (await writer.WriteClosedAsync(Ct)).SelectMany(f => kept.Lines(f.Name))];
    }

    private void MakePublisher(string did)
    {
        // Counts fade from the first minute, so it takes a post or two past ten.
        for (var i = 0; i < 12; i++)
        {
            listener.Handle(Events.Post(did, $"earlier{i}", Events.Us(14, i), text: "Short.", link: "https://news.example.com/a"));
        }
    }

    [Fact]
    public async Task A_post_in_English_or_with_no_language_tag_goes_to_the_archive_and_is_counted_and_others_do_neither()
    {
        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1), langs: ["en"]));
        listener.Handle(Events.Post(Events.Rep, "p2", Events.Us(15, 2)));
        listener.Handle(Events.Post(Events.Rep, "p3", Events.Us(15, 3), langs: ["ja"]));
        listener.Handle(Events.Repost(Events.Rep, "r1", Events.Us(15, 4), Events.PostUri(Events.Stranger, "x")));

        Assert.Equal(2, (await Archived()).Length);
        Assert.Equal(2, tallies.Of(Events.Rep, Events.Us(15, 5))!.Value.Posts, 2);
        Assert.Equal((3, Events.Us(15, 4)), (status.Posts, status.LastEventUs));
    }

    [Fact]
    public void Replies_quotes_and_reposts_are_counted_for_the_account_they_answer_unless_the_post_is_in_another_language()
    {
        var theirs = Events.PostUri(Events.Stranger, "x");

        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1), replyTo: theirs));
        listener.Handle(Events.Post(Events.Rep, "p2", Events.Us(15, 2), quote: theirs));
        listener.Handle(Events.Repost(Events.Reporter, "r1", Events.Us(15, 3), theirs));
        listener.Handle(Events.Post(Events.Rep, "p3", Events.Us(15, 4), replyTo: theirs, langs: ["ja"]));

        Assert.Equal(3, tallies.Of(Events.Stranger, Events.Us(15, 5))!.Value.Responses, 2);
        // The reply counts as a post of the replier's, and not as one of its own.
        Assert.Equal(2, tallies.Of(Events.Rep, Events.Us(15, 5))!.Value.Posts, 2);
        Assert.Equal(1, tallies.Of(Events.Rep, Events.Us(15, 5))!.Value.Originals, 2);
    }

    [Fact]
    public void A_publishers_post_is_sent_to_be_scored_and_a_strangers_isnt()
    {
        MakePublisher(Events.Reporter);
        var before = status.Sent.Publisher;
        Assert.InRange(before, 1, 2);

        listener.Handle(Events.Post(Events.Reporter, "p1", Events.Us(15, 1), text: Words, link: "https://news.example.com/b"));
        listener.Handle(Events.Post(Events.Stranger, "p2", Events.Us(15, 2), text: Words));

        Assert.Equal((before + 1, 0, 0), status.Sent);
        Assert.Equal(before + 1, scorer.Counts.Waiting);
    }

    [Fact]
    public void A_post_by_an_account_that_draws_attention_is_sent_to_be_scored()
    {
        for (var i = 0; i < 30; i++)
        {
            listener.Handle(Events.Repost($"did:plc:fan{i}", "r", Events.Us(14, i), Events.PostUri(Events.Rep, "x")));
        }

        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1), text: Words));

        Assert.Equal((0, 1, 0), status.Sent);
    }

    [Fact]
    public void A_strangers_post_is_sent_to_be_scored_when_it_is_drawn()
    {
        options.Gate.DrawOneIn = 1;

        listener.Handle(Events.Post(Events.Stranger, "p1", Events.Us(15, 1), text: Words));

        Assert.Equal((0, 0, 1), status.Sent);
    }

    [Fact]
    public void A_reply_to_another_account_and_a_post_of_a_few_words_arent_scored_and_a_thread_is()
    {
        options.Gate.DrawOneIn = 1;

        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1), text: Words, replyTo: Events.PostUri(Events.Stranger, "x")));
        listener.Handle(Events.Post(Events.Rep, "p2", Events.Us(15, 2), text: "Too short."));
        listener.Handle(Events.Post(Events.Rep, "p3", Events.Us(15, 3), text: Words, langs: ["ja"]));
        Assert.Equal(0, scorer.Counts.Waiting);

        listener.Handle(Events.Post(Events.Rep, "p4", Events.Us(15, 4), text: Words, replyTo: Events.PostUri(Events.Rep, "p2")));
        // A few words and a link: the link's card says what the story is.
        listener.Handle(Events.Post(Events.Rep, "p5", Events.Us(15, 5), text: "New:", link: "https://news.example.com/a"));

        Assert.Equal(2, scorer.Counts.Waiting);
    }

    [Fact]
    public async Task What_the_stream_repeats_after_a_restart_isnt_archived_or_counted_twice()
    {
        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1)));
        listener.Handle(Events.Repost(Events.Reporter, "r1", Events.Us(15, 2), Events.PostUri(Events.Rep, "p1")));
        // As the reader does when it opens the stream again.
        listener.ArchivedThroughUs = Events.Us(15, 1);
        listener.CountedThroughUs = tallies.ThroughUs;

        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1)));
        listener.Handle(Events.Repost(Events.Reporter, "r1", Events.Us(15, 2), Events.PostUri(Events.Rep, "p1")));
        listener.Handle(Events.Post(Events.Rep, "p2", Events.Us(15, 3)));

        var rep = tallies.Of(Events.Rep, Events.Us(15, 4))!.Value;
        Assert.Equal(2, rep.Posts, 2);
        Assert.Equal(1, rep.Responses, 2);
        // The first post is held from the first time, and its repeat adds nothing.
        Assert.Equal(2, (await Archived()).Length);
    }

    [Fact]
    public async Task Records_that_share_a_moment_are_each_archived_and_counted()
    {
        // One commit can carry several records, and the stream gives them one time.
        listener.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1)));
        listener.Handle(Events.Post(Events.Rep, "p2", Events.Us(15, 1)));
        listener.Handle(Events.Repost(Events.Reporter, "r1", Events.Us(15, 1), Events.PostUri(Events.Rep, "p1")));

        var rep = tallies.Of(Events.Rep, Events.Us(15, 2))!.Value;
        Assert.Equal(2, rep.Posts, 2);
        Assert.Equal(1, rep.Responses, 2);
        Assert.Equal(2, (await Archived()).Length);
    }

    [Fact]
    public void Without_a_model_nothing_is_sent_to_be_scored_and_the_rest_goes_on()
    {
        options.Gate.DrawOneIn = 1;
        var given = Options.Create(options);
        var unready = new Scorer(store, new OnnxEmbedder(
            Options.Create(new ListeningOptions { ModelFolder = Path.Combine(Path.GetTempPath(), "no-model-here") }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OnnxEmbedder>.Instance), given);
        var plain = new Listener(tallies, unready, writer, status, given);

        plain.Handle(Events.Post(Events.Rep, "p1", Events.Us(15, 1), text: Words));

        Assert.Equal((0, 0, 0), status.Sent);
        Assert.Equal(1, tallies.Of(Events.Rep, Events.Us(15, 2))!.Value.Posts, 2);
    }
}
