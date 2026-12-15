using Npgsql;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>What the follow list and the feed's entries promise, wherever they are kept.</summary>
public abstract class ListeningStoreTests
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IListeningStore Store { get; }

    /// <summary>Skips the test where the store can't be reached.</summary>
    protected virtual void Needs()
    {
    }

    private static Followed Account(string did) => new(did, did[8..] + ".example.com", "A made-up account", new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));

    private static FeedEntry Entry(string author, string rkey, long us, string? by = null, string? repost = null) =>
        new(0, Events.PostUri(author, rkey), author, by ?? author, repost, us);

    [Fact]
    public async Task An_account_is_on_the_list_once()
    {
        Needs();

        var first = await Store.FollowAsync([Account(Events.Rep), Account(Events.Reporter)], Ct);
        var again = await Store.FollowAsync([Account(Events.Rep), Account(Events.Stranger)], Ct);

        Assert.Equal([Events.Rep, Events.Reporter], first.Select(f => f.Did).Order());
        Assert.Equal([Events.Stranger], again.Select(f => f.Did));
        var all = await Store.FollowsAsync(Ct);
        Assert.Equal(3, all.Count);
        Assert.Equal(Account(Events.Rep), all.Single(f => f.Did == Events.Rep));
    }

    [Fact]
    public async Task A_post_is_on_the_feed_once_and_pages_come_newest_first()
    {
        Needs();
        await Store.FollowAsync([Account(Events.Rep)], Ct);

        Assert.True(await Store.AddAsync(Entry(Events.Rep, "p1", 100), Ct));
        Assert.True(await Store.AddAsync(Entry(Events.Rep, "p2", 200), Ct));
        Assert.True(await Store.AddAsync(Entry(Events.Rep, "p3", 200), Ct));
        Assert.True(await Store.AddAsync(Entry(Events.Stranger, "x", 300, Events.Rep, $"at://{Events.Rep}/app.bsky.feed.repost/r1"), Ct));
        Assert.False(await Store.AddAsync(Entry(Events.Rep, "p1", 400), Ct));

        var first = await Store.PageAsync(2, null, null, Ct);
        var second = await Store.PageAsync(2, first[^1].AtUs, first[^1].Id, Ct);
        var third = await Store.PageAsync(2, second[^1].AtUs, second[^1].Id, Ct);

        Assert.Equal(
            [Events.PostUri(Events.Stranger, "x"), Events.PostUri(Events.Rep, "p3"), Events.PostUri(Events.Rep, "p2"), Events.PostUri(Events.Rep, "p1")],
            first.Concat(second).Select(e => e.PostUri));
        Assert.Empty(third);
        Assert.Equal($"at://{Events.Rep}/app.bsky.feed.repost/r1", first[0].RepostUri);
        Assert.Equal(4, await Store.CountAsync(Ct));
        Assert.Equal([Events.Rep, Events.Stranger], (await Store.PostAuthorsAsync(Ct)).Order());
    }

    [Fact]
    public async Task Entries_come_off_by_post_by_repost_by_age_and_with_their_account()
    {
        Needs();
        await Store.FollowAsync([Account(Events.Rep), Account(Events.Reporter)], Ct);
        await Store.AddAsync(Entry(Events.Rep, "old", 100), Ct);
        await Store.AddAsync(Entry(Events.Rep, "deleted", 200), Ct);
        await Store.AddAsync(Entry(Events.Stranger, "x", 300, Events.Rep, $"at://{Events.Rep}/app.bsky.feed.repost/r1"), Ct);
        await Store.AddAsync(Entry(Events.Reporter, "theirs", 400), Ct);
        await Store.AddAsync(Entry(Events.Stranger, "y", 500, Events.Reporter, $"at://{Events.Reporter}/app.bsky.feed.repost/r2"), Ct);
        await Store.AddAsync(Entry(Events.Rep, "kept", 600), Ct);

        await Store.RemovePostAsync(Events.PostUri(Events.Rep, "deleted"), Ct);
        await Store.RemoveRepostAsync($"at://{Events.Rep}/app.bsky.feed.repost/r1", Ct);
        await Store.TrimAsync(150, Ct);
        var gone = await Store.UnfollowAsync([Events.Reporter, Events.Stranger], Ct);

        Assert.Equal([Events.Reporter], gone);
        Assert.Equal([Events.PostUri(Events.Rep, "kept")], (await Store.PageAsync(10, null, null, Ct)).Select(e => e.PostUri));
        Assert.Equal([Events.Rep], (await Store.FollowsAsync(Ct)).Select(f => f.Did));
    }

    [Fact]
    public async Task Signals_are_kept_as_they_come_and_counted_by_event()
    {
        Needs();
        var at = new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
        var (first, second) = (Events.PostUri(Events.Rep, "p1"), Events.PostUri(Events.Rep, "p2"));

        Assert.Empty(await Store.SignalCountsAsync(Ct));
        await Store.SignalAsync([], Ct);
        await Store.SignalAsync([new("did:plc:viewer", first, "interactionSeen", "feed", at), new("did:plc:viewer", second, "interactionSeen", "feed", at)], Ct);
        await Store.SignalAsync([new("did:plc:another", first, "requestMore", null, at)], Ct);
        // Seen again, and a change of mind: each is kept, and nothing is replaced.
        await Store.SignalAsync(
            [
                new("did:plc:viewer", first, "interactionSeen", "feed", at.AddMinutes(1)),
                new("did:plc:viewer", first, "requestMore", "feed", at.AddMinutes(1)),
                new("did:plc:viewer", first, "requestLess", "feed", at.AddMinutes(2)),
            ], Ct);

        Assert.Equal(
            [("interactionSeen", 3L), ("requestLess", 1L), ("requestMore", 2L)],
            (await Store.SignalCountsAsync(Ct)).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => (c.Key, c.Value)));
    }

    [Fact]
    public async Task The_readers_place_is_kept()
    {
        Needs();

        Assert.Null(await Store.CursorAsync(Ct));
        await Store.SaveCursorAsync(1_797_000_000_000_000, Ct);
        await Store.SaveCursorAsync(1_797_000_000_000_500, Ct);

        Assert.Equal(1_797_000_000_000_500, await Store.CursorAsync(Ct));
    }

    private static readonly DateTimeOffset At = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);

    private static PostScore Score(string uri, float? score, float first = 1) =>
        new(uri, "made-up-model", score is null ? null : [first, 0.5f, -0.25f], score, At);

    private static FeedSignal Signal(string uri, string happened, int minute) =>
        new("did:plc:viewer", uri, happened, "feed", At.AddMinutes(minute));

    [Fact]
    public async Task A_post_waits_for_a_score_until_it_has_one_and_a_later_score_replaces_it()
    {
        Needs();
        await Store.AddAsync(Entry(Events.Rep, "p1", 100), Ct);
        await Store.AddAsync(Entry(Events.Rep, "p2", 200), Ct);
        await Store.AddAsync(Entry(Events.Rep, "p3", 300), Ct);
        var (p1, p2, p3) = (Events.PostUri(Events.Rep, "p1"), Events.PostUri(Events.Rep, "p2"), Events.PostUri(Events.Rep, "p3"));

        Assert.Equal([p3, p2], await Store.UnscoredAsync(2, Ct));
        await Store.ScoreAsync([Score(p1, 0.25f), Score(p2, null)], Ct);
        await Store.ScoreAsync([Score(p1, -0.5f, 0.75f)], Ct);

        Assert.Equal([p3], await Store.UnscoredAsync(10, Ct));
        var kept = (await Store.ScoresAsync([p1, p2, p3, p1], Ct)).OrderBy(s => s.PostUri).ToList();
        Assert.Equal([p1, p2], kept.Select(s => s.PostUri));
        Assert.Equal(-0.5f, kept[0].Score);
        Assert.Equal([0.75f, 0.5f, -0.25f], kept[0].Vector!);
        Assert.Equal("made-up-model", kept[0].Model);
        Assert.Equal(At, kept[0].At);
        Assert.Null(kept[1].Score);
        Assert.Null(kept[1].Vector);
        Assert.Equal(new ScoreCounts(1, 1, 1, 1), await Store.ScoreCountsAsync(0, Ct));
        Assert.Equal(new ScoreCounts(1, 1, 0, 1), await Store.ScoreCountsAsync(-0.75f, Ct));
    }

    [Fact]
    public async Task A_page_can_be_only_the_posts_scored_under_a_line_or_only_those_at_or_over_it()
    {
        Needs();
        foreach (var (rkey, us) in new[] { ("p1", 100), ("p2", 200), ("p3", 300), ("p4", 400), ("p5", 500) })
        {
            await Store.AddAsync(Entry(Events.Rep, rkey, us), Ct);
        }
        string Uri(string rkey) => Events.PostUri(Events.Rep, rkey);
        await Store.ScoreAsync([Score(Uri("p1"), -0.25f), Score(Uri("p2"), 0.25f), Score(Uri("p3"), -0.5f), Score(Uri("p4"), null)], Ct);

        var under = await Store.PageAsync(1, null, null, Ct, below: 0);
        var next = await Store.PageAsync(5, under[0].AtUs, under[0].Id, Ct, below: 0);
        var over = await Store.PageAsync(5, null, null, Ct, atLeast: 0);
        var every = await Store.PageAsync(5, null, null, Ct);
        var filtered = await Store.PageAsync(5, null, null, Ct, notBelow: 0);

        // The feed with filtering on keeps a post with no score, and one with nothing to score.
        Assert.Equal([Uri("p5"), Uri("p4"), Uri("p2")], filtered.Select(e => e.PostUri));
        // A post with no score, or with nothing to score, is on neither side.
        Assert.Equal([Uri("p3")], under.Select(e => e.PostUri));
        Assert.Equal([Uri("p1")], next.Select(e => e.PostUri));
        Assert.Equal([Uri("p2")], over.Select(e => e.PostUri));
        Assert.Equal(5, every.Count);
    }

    [Fact]
    public async Task An_account_has_a_kind_and_the_posts_of_a_member_or_a_committee_are_never_among_those_left_out()
    {
        Needs();
        await Store.FollowAsync([Account(Events.Rep) with { Kind = AccountKinds.Member }, Account(Events.Reporter)], Ct);
        await Store.AddAsync(Entry(Events.Rep, "own", 100), Ct);
        await Store.AddAsync(Entry(Events.Reporter, "story", 200), Ct);
        await Store.AddAsync(Entry(Events.Stranger, "reposted", 300, Events.Rep, $"at://{Events.Rep}/app.bsky.feed.repost/r1"), Ct);
        string[] uris = [Events.PostUri(Events.Rep, "own"), Events.PostUri(Events.Reporter, "story"), Events.PostUri(Events.Stranger, "reposted")];
        await Store.ScoreAsync([.. uris.Select(u => Score(u, -0.5f))], Ct);

        Assert.Equal([AccountKinds.Other, AccountKinds.Member], (await Store.FollowsAsync(Ct)).OrderBy(f => f.Did).Select(f => f.Kind).Reverse());
        Assert.Equal([uris[1]], (await Store.PageAsync(5, null, null, Ct, below: 0)).Select(e => e.PostUri));
        // What a member wrote or reposted is kept, however it scored.
        Assert.Equal([uris[2], uris[0]], (await Store.PageAsync(5, null, null, Ct, atLeast: 0)).Select(e => e.PostUri));
        Assert.Equal([uris[2], uris[0]], (await Store.PageAsync(5, null, null, Ct, notBelow: 0)).Select(e => e.PostUri));
        Assert.Equal(new ScoreCounts(0, 3, 1, 0), await Store.ScoreCountsAsync(0, Ct));

        var changed = await Store.SetKindAsync([Events.Rep, Events.Reporter, Events.Stranger], AccountKinds.News, Ct);
        await Store.SetKindAsync([Events.Reporter], AccountKinds.Committee, Ct);

        Assert.Equal([Events.Rep, Events.Reporter], changed.Select(c => c.Did).Order());
        Assert.All(changed, c => Assert.Equal(AccountKinds.News, c.Kind));
        Assert.Equal([uris[2], uris[0]], (await Store.PageAsync(5, null, null, Ct, below: 0)).Select(e => e.PostUri));
        Assert.Equal([uris[1]], (await Store.PageAsync(5, null, null, Ct, atLeast: 0)).Select(e => e.PostUri));
    }

    [Fact]
    public async Task The_examples_are_the_scored_posts_viewers_marked_and_what_was_chosen_from_the_menu_decides()
    {
        Needs();
        string Uri(string rkey) => Events.PostUri(Events.Rep, rkey);
        await Store.ScoreAsync(
            [Score(Uri("liked"), 0.25f), Score(Uri("changed"), 0.25f), Score(Uri("back"), 0.25f), Score(Uri("seen"), 0.25f), Score(Uri("silent"), null)], Ct);
        await Store.SignalAsync(
        [
            Signal(Uri("liked"), "interactionLike", 1),
            Signal(Uri("changed"), "requestLess", 2), Signal(Uri("changed"), "interactionRepost", 3),
            Signal(Uri("back"), "requestLess", 4), Signal(Uri("back"), "requestMore", 5),
            Signal(Uri("seen"), "interactionSeen", 6), Signal(Uri("seen"), "clickthroughItem", 7),
            Signal(Uri("silent"), "requestLess", 8), Signal(Uri("unscored"), "requestMore", 9),
        ], Ct);

        var examples = (await Store.ExamplesAsync(Ct)).OrderBy(e => e.PostUri).ToList();

        Assert.Equal(
            [(Uri("back"), true), (Uri("changed"), false), (Uri("liked"), true)],
            examples.Select(e => (e.PostUri, e.More)));
        Assert.Equal([1f, 0.5f, -0.25f], examples[0].Vector);
        Assert.Equal(At.AddMinutes(5), examples[0].At);
    }

    [Fact]
    public async Task A_score_is_dropped_once_its_post_is_off_the_feed_unless_a_viewer_marked_it()
    {
        Needs();
        string Uri(string rkey) => Events.PostUri(Events.Rep, rkey);
        await Store.AddAsync(Entry(Events.Rep, "on", 100), Ct);
        await Store.ScoreAsync([Score(Uri("on"), 0.25f), Score(Uri("marked"), 0.25f), Score(Uri("seen"), 0.25f), Score(Uri("gone"), 0.25f)], Ct);
        await Store.SignalAsync([Signal(Uri("marked"), "requestLess", 1), Signal(Uri("seen"), "interactionSeen", 2)], Ct);

        await Store.TrimScoresAsync(Ct);

        Assert.Equal(
            [Uri("marked"), Uri("on")],
            (await Store.ScoresAsync([Uri("on"), Uri("marked"), Uri("seen"), Uri("gone")], Ct)).Select(s => s.PostUri).Order());
    }

    [Fact]
    public async Task Every_score_can_be_read_a_batch_at_a_time()
    {
        Needs();
        var uris = Enumerable.Range(0, 5).Select(i => Events.PostUri(Events.Rep, $"p{i}")).ToList();
        await Store.ScoreAsync([.. uris.Select(u => Score(u, 0.25f))], Ct);

        var first = await Store.ScoresAfterAsync(null, 2, Ct);
        var second = await Store.ScoresAfterAsync(first[^1].PostUri, 2, Ct);
        var third = await Store.ScoresAfterAsync(second[^1].PostUri, 2, Ct);

        Assert.Equal(uris, first.Concat(second).Concat(third).Select(s => s.PostUri));
    }

    [Fact]
    public async Task The_topic_is_kept_as_it_was_last_set()
    {
        Needs();

        Assert.Null(await Store.TopicAsync(Ct));
        await Store.SaveTopicAsync("""{"line":0,"more":[]}""", Ct);
        await Store.SaveTopicAsync("""{"line":0.25,"more":[]}""", Ct);

        Assert.Equal(0.25, System.Text.Json.Nodes.JsonNode.Parse((await Store.TopicAsync(Ct))!)!["line"]!.GetValue<double>());
    }

    [Fact]
    public async Task The_desks_views_divide_the_feed_by_score_and_kind_and_marks_are_the_latest_chosen()
    {
        Needs();
        await Store.FollowAsync([Account(Events.Rep) with { Kind = AccountKinds.Member }, Account(Events.Reporter) with { Kind = AccountKinds.News }], Ct);
        var at = new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
        string[] keys = ["high", "near-over", "near-under", "low", "waiting"];
        for (var i = 0; i < keys.Length; i++)
        {
            await Store.AddAsync(Entry(Events.Reporter, keys[i], 100 + i), Ct);
        }
        await Store.AddAsync(Entry(Events.Rep, "member-low", 200), Ct);
        string Uri(string key) => Events.PostUri(Events.Reporter, key);
        var member = Events.PostUri(Events.Rep, "member-low");
        await Store.ScoreAsync(
        [
            new PostScore(Uri("high"), "m", [1f], 0.3f, at), new PostScore(Uri("near-over"), "m", [1f], 0.02f, at),
            new PostScore(Uri("near-under"), "m", [1f], -0.02f, at), new PostScore(Uri("low"), "m", [1f], -0.3f, at),
            new PostScore(member, "m", [1f], -0.3f, at),
        ], Ct);

        async Task<string[]> Page(DeskView view, bool unmarkedOnly = false) =>
            [.. (await Store.DeskPageAsync(view, 0f, 0.05f, unmarkedOnly, 10, null, null, Ct)).Select(e => e.PostUri)];

        // A post waiting for its score and a member's post are kept; the member's is never borderline or left out.
        Assert.Equal([member, Uri("waiting"), Uri("near-over"), Uri("high")], await Page(DeskView.Kept));
        Assert.Equal([Uri("low"), Uri("near-under")], await Page(DeskView.LeftOut));
        Assert.Equal([Uri("near-under"), Uri("near-over")], await Page(DeskView.Borderline));

        await Store.SignalAsync(
        [
            new FeedSignal("entra:made-up", Uri("high"), ListeningSignals.Less, "desk", at),
            new FeedSignal("entra:made-up", Uri("high"), ListeningSignals.More, "desk", at.AddMinutes(1)),
            new FeedSignal("entra:made-up", Uri("near-over"), ListeningSignals.Less, "desk", at),
            new FeedSignal("entra:made-up", Uri("low"), ListeningSignals.More, "desk", at),
            new FeedSignal("entra:made-up", Uri("low"), ListeningSignals.Cleared, "desk", at.AddMinutes(1)),
            // Seeing or liking a post is no mark.
            new FeedSignal("did:plc:viewer", Uri("near-under"), "interactionLike", "feed", at),
        ], Ct);

        var marks = await Store.MarksAsync([Uri("high"), Uri("near-over"), Uri("near-under"), Uri("low"), member], Ct);
        Assert.Equal(2, marks.Count);
        Assert.Equal(ListeningSignals.More, marks[Uri("high")]);
        Assert.Equal(ListeningSignals.Less, marks[Uri("near-over")]);
        Assert.Equal([member, Uri("waiting")], await Page(DeskView.Kept, unmarkedOnly: true));
        Assert.Equal([Uri("low"), Uri("near-under")], await Page(DeskView.LeftOut, unmarkedOnly: true));
        Assert.Equal(
            new DeskCounts(new ViewCount(4, 2), new ViewCount(2, 2), new ViewCount(2, 1)),
            await Store.DeskCountsAsync(0f, 0.05f, Ct));
        // A mark taken back makes the post no example; a like still does, where nothing was chosen.
        Assert.Equal(
            [(Uri("high"), true), (Uri("near-over"), false), (Uri("near-under"), true)],
            (await Store.ExamplesAsync(Ct)).Select(e => (e.PostUri, e.More)).OrderBy(e => e.PostUri, StringComparer.Ordinal));
        var page = await Store.DeskPageAsync(DeskView.Kept, 0f, 0.05f, false, 2, null, null, Ct);
        var rest = await Store.DeskPageAsync(DeskView.Kept, 0f, 0.05f, false, 2, page[^1].AtUs, page[^1].Id, Ct);
        Assert.Equal([Uri("near-over"), Uri("high")], rest.Select(e => e.PostUri));
    }
}

public sealed class InMemoryListeningStoreTests : ListeningStoreTests
{
    protected override IListeningStore Store { get; } = new InMemoryListeningStore();
}

/// <summary>
/// Against a real Postgres, where SOCIAL_TEST_POSTGRES names a database, as
/// the workflow does; skipped elsewhere. Each test starts from empty tables.
/// </summary>
public sealed class PostgresListeningStoreTests : ListeningStoreTests, IAsyncLifetime
{
    private static readonly string? Database = Environment.GetEnvironmentVariable("SOCIAL_TEST_POSTGRES");
    private NpgsqlDataSource? source;
    private PostgresListeningStore store = null!;

    protected override IListeningStore Store => store;

    protected override void Needs() =>
        Assert.SkipWhen(string.IsNullOrEmpty(Database), "SOCIAL_TEST_POSTGRES names no database.");

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Database))
        {
            return;
        }
        source = NpgsqlDataSource.Create(Database);
        store = new PostgresListeningStore(source);
        await store.PrepareAsync(Ct);
        await using var clear = source.CreateCommand("truncate follow_list, feed_entries, feed_signals, listening_state, post_scores, feed_topic");
        await clear.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (source is not null)
        {
            await source.DisposeAsync();
        }
    }
}
