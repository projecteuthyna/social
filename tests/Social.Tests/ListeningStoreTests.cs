using Npgsql;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>What listening's store promises, wherever it keeps things. Every account and post is made up.</summary>
public abstract class ListeningStoreTests
{
    private const string Agenda = "agenda";
    private const string Other = "other";
    private static readonly Bar Bar = new(0f, 0.35f, 0.05f);

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract IListeningStore Store { get; }

    /// <summary>Skips the test where the store can't be reached.</summary>
    protected virtual void Needs()
    {
    }

    private static string Uri(string rkey) => Events.PostUri(Events.Reporter, rkey);

    private static ScoredPost Post(string rkey, int minute, float score, float closeness, string channel = Agenda, string why = GateReasons.Publisher) =>
        new(Uri(rkey), Events.Reporter, Events.Us(15, minute), why, "made-up-model", [minute, 0.5f], [new ChannelScore(channel, score, closeness)]);

    private Task Mark(string rkey, string mark, int second, string channel = Agenda, string by = "entra:someone") =>
        Store.MarkAsync(new ChannelMark(channel, Uri(rkey), mark, by, new DateTimeOffset(2026, 12, 12, 16, 0, second, TimeSpan.Zero)), Ct);

    private async Task<string[]> Page(ChannelView view, bool unmarkedOnly = false, string channel = Agenda) =>
        [.. (await Store.PageAsync(channel, view, Bar, unmarkedOnly, 50, null, null, Ct)).Select(p => p.PostUri)];

    [Fact]
    public async Task The_readers_place_is_kept()
    {
        Needs();
        Assert.Null(await Store.CursorAsync(Ct));

        await Store.SaveCursorAsync(100, Ct);
        await Store.SaveCursorAsync(250, Ct);

        Assert.Equal(250, await Store.CursorAsync(Ct));
    }

    [Fact]
    public async Task Tallies_are_saved_as_they_change_with_how_far_the_counting_has_got_and_forgotten_accounts_go()
    {
        Needs();
        Assert.Equal((0, 0L, 0L), await Counted());
        var reporter = new Tally(12, 11, 10, "news.example.com", 9, 3.5f, 500);
        var stranger = new Tally(1, 0, 0, null, 0, 0, 400);

        await Store.SaveTalliesAsync(new TallyChanges([(Events.Reporter, reporter), (Events.Stranger, stranger)], []), 100, 500, Ct);
        await Store.SaveTalliesAsync(
            new TallyChanges([(Events.Reporter, reporter with { Posts = 13, AtUs = 600 })], [Events.Stranger, "did:plc:neverkept"]), 100, 600, Ct);

        var (tallies, since, through) = await Store.TalliesAsync(Ct);
        var (did, kept) = Assert.Single(tallies);
        Assert.Equal((Events.Reporter, 100L, 600L), (did, since, through));
        Assert.Equal(reporter with { Posts = 13, AtUs = 600 }, kept);

        async Task<(int, long, long)> Counted()
        {
            var read = await Store.TalliesAsync(Ct);
            return (read.Tallies.Count, read.SinceUs, read.ThroughUs);
        }
    }

    [Fact]
    public async Task A_channel_is_kept_by_its_key_and_takes_a_new_name_and_definition()
    {
        Needs();
        Assert.Empty(await Store.ChannelsAsync(Ct));

        await Store.SaveChannelAsync(new ChannelDoc(Agenda, "Agenda", """{"line":0}"""), Ct);
        await Store.SaveChannelAsync(new ChannelDoc(Other, "Other", """{"line":0.1}"""), Ct);
        await Store.SaveChannelAsync(new ChannelDoc(Agenda, "Legislative agenda", """{"line":0.2}"""), Ct);

        var channels = (await Store.ChannelsAsync(Ct)).OrderBy(c => c.Key).ToList();
        Assert.Equal([(Agenda, "Legislative agenda"), (Other, "Other")], channels.Select(c => (c.Key, c.Name)));
        Assert.Contains("0.2", channels[0].Doc);
    }

    [Fact]
    public async Task A_channels_posts_are_the_ones_over_its_bar_newest_first_and_the_ones_just_under_it_are_beside_it()
    {
        Needs();
        await Store.KeepAsync(
        [
            Post("in-old", 1, 0.2f, 0.6f),
            Post("in-new", 5, 0.01f, 0.35f),
            Post("low-score", 2, -0.03f, 0.6f),
            Post("far", 3, 0.2f, 0.31f),
            Post("nowhere", 4, -0.2f, 0.6f),
            Post("elsewhere", 6, 0.3f, 0.7f, channel: Other),
        ], Ct);

        Assert.Equal([Uri("in-new"), Uri("in-old")], await Page(ChannelView.In));
        Assert.Equal([Uri("far"), Uri("low-score")], await Page(ChannelView.Outside));
        Assert.Equal([Uri("elsewhere")], await Page(ChannelView.In, channel: Other));
        var counts = await Store.CountsAsync(Agenda, Bar, Ct);
        Assert.Equal((2, 2), (counts.In.All, counts.Outside.All));

        var post = (await Store.PageAsync(Agenda, ChannelView.In, Bar, false, 50, null, null, Ct))[0];
        Assert.Equal(new ChannelPost(Agenda, Uri("in-new"), Events.Reporter, Events.Us(15, 5), GateReasons.Publisher, 0.01f, 0.35f), post);
        Assert.Equal(post, await Store.PostAsync(Agenda, Uri("in-new"), Ct));
        Assert.Null(await Store.PostAsync(Other, Uri("in-new"), Ct));
        Assert.Equal(new[] { 5f, 0.5f }, await Store.VectorAsync(Uri("in-new"), Ct));
        Assert.Null(await Store.VectorAsync(Uri("never"), Ct));
    }

    [Fact]
    public async Task A_page_starts_after_the_last_post_of_the_one_before()
    {
        Needs();
        await Store.KeepAsync([Post("a", 1, 0.2f, 0.6f), Post("b", 2, 0.2f, 0.6f), Post("c", 2, 0.2f, 0.6f), Post("d", 3, 0.2f, 0.6f)], Ct);

        var first = await Store.PageAsync(Agenda, ChannelView.In, Bar, false, 2, null, null, Ct);
        var second = await Store.PageAsync(Agenda, ChannelView.In, Bar, false, 2, first[^1].AtUs, first[^1].PostUri, Ct);

        // Two posts of the same moment come in the order of their addresses, last first.
        Assert.Equal([Uri("d"), Uri("c")], first.Select(p => p.PostUri));
        Assert.Equal([Uri("b"), Uri("a")], second.Select(p => p.PostUri));
    }

    [Fact]
    public async Task A_post_kept_again_takes_the_new_scores_and_can_be_in_more_than_one_channel()
    {
        Needs();
        await Store.KeepAsync([Post("p", 1, 0.2f, 0.6f)], Ct);

        await Store.KeepAsync(
        [
            new ScoredPost(Uri("p"), Events.Reporter, Events.Us(15, 1), GateReasons.Attention, "made-up-model", [9f],
                [new ChannelScore(Agenda, -0.02f, 0.5f), new ChannelScore(Other, 0.4f, 0.8f)]),
        ], Ct);

        Assert.Empty(await Page(ChannelView.In));
        Assert.Equal([Uri("p")], await Page(ChannelView.Outside));
        Assert.Equal([Uri("p")], await Page(ChannelView.In, channel: Other));
        Assert.Equal(GateReasons.Attention, (await Store.PostAsync(Other, Uri("p"), Ct))!.Why);
        Assert.Equal(new[] { 9f }, await Store.VectorAsync(Uri("p"), Ct));
    }

    [Fact]
    public async Task The_latest_mark_on_a_post_decides_and_one_taken_back_is_no_mark()
    {
        Needs();
        await Store.KeepAsync([Post("a", 1, 0.2f, 0.6f), Post("b", 2, 0.2f, 0.6f), Post("c", 3, 0.2f, 0.6f)], Ct);
        await Mark("a", Marks.Less, 1);
        await Mark("a", Marks.More, 2, by: "entra:another");
        await Mark("b", Marks.Less, 3);
        await Mark("c", Marks.More, 4);
        await Mark("c", Marks.None, 5);
        await Mark("b", Marks.More, 6, channel: Other);

        var marks = await Store.MarksAsync(Agenda, [Uri("a"), Uri("b"), Uri("c"), Uri("never")], Ct);

        Assert.Equal([(Uri("a"), Marks.More), (Uri("b"), Marks.Less)], marks.OrderBy(m => m.Key).Select(m => (m.Key, m.Value)));
        Assert.Equal([Uri("c")], await Page(ChannelView.In, unmarkedOnly: true));
        var counts = await Store.CountsAsync(Agenda, Bar, Ct);
        Assert.Equal((3, 1), (counts.In.All, counts.In.Unmarked));
    }

    [Fact]
    public async Task The_examples_are_the_marked_posts_of_each_channel_with_their_vectors()
    {
        Needs();
        await Store.KeepAsync([Post("a", 1, 0.2f, 0.6f), Post("b", 2, 0.2f, 0.6f), Post("c", 3, 0.2f, 0.6f)], Ct);
        await Mark("a", Marks.Less, 1);
        await Mark("b", Marks.More, 2);
        await Mark("b", Marks.More, 3, channel: Other);
        await Mark("c", Marks.More, 4);
        await Mark("c", Marks.None, 5);
        // A mark on a post that isn't kept has no vector to be an example with.
        await Mark("never", Marks.More, 6);

        var examples = (await Store.ExamplesAsync(Ct)).OrderBy(e => e.Channel).ThenBy(e => e.PostUri).ToList();

        Assert.Equal(
            [(Agenda, Uri("a"), false), (Agenda, Uri("b"), true), (Other, Uri("b"), true)],
            examples.Select(e => (e.Channel, e.PostUri, e.More)));
        Assert.Equal([1f, 0.5f], examples[0].Vector);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 16, 0, 1, TimeSpan.Zero), examples[0].At);
    }

    [Fact]
    public async Task A_channels_kept_posts_are_read_a_batch_at_a_time_and_given_new_scores()
    {
        Needs();
        await Store.KeepAsync(
            [Post("a", 3, 0.2f, 0.6f), Post("b", 2, 0.2f, 0.6f), Post("c", 1, 0.2f, 0.6f), Post("z", 4, 0.2f, 0.6f, channel: Other)], Ct);

        var first = await Store.KeptAfterAsync(Agenda, null, 2, Ct);
        var rest = await Store.KeptAfterAsync(Agenda, first[^1].PostUri, 2, Ct);
        await Store.RescoreAsync(Agenda, [(Uri("a"), -0.5f, 0.1f), (Uri("b"), -0.01f, 0.4f)], Ct);

        Assert.Equal([Uri("a"), Uri("b")], first.Select(p => p.PostUri));
        Assert.Equal([3f, 0.5f], first[0].Vector);
        Assert.Equal([Uri("c")], rest.Select(p => p.PostUri));
        Assert.Equal([Uri("c")], await Page(ChannelView.In));
        Assert.Equal([Uri("b")], await Page(ChannelView.Outside));
        Assert.Equal(-0.5f, (await Store.PostAsync(Agenda, Uri("a"), Ct))!.Score);
        Assert.Equal([Uri("z")], await Page(ChannelView.In, channel: Other));
    }

    [Fact]
    public async Task Old_posts_are_dropped_unless_someone_marked_them()
    {
        Needs();
        await Store.KeepAsync([Post("old", 1, 0.2f, 0.6f), Post("old-marked", 2, 0.2f, 0.6f), Post("old-unmarked", 3, 0.2f, 0.6f), Post("new", 30, 0.2f, 0.6f)], Ct);
        await Mark("old-marked", Marks.Less, 1);
        await Mark("old-unmarked", Marks.More, 2);
        await Mark("old-unmarked", Marks.None, 3);

        await Store.TrimAsync(Events.Us(15, 10), Ct);

        Assert.Equal([Uri("new"), Uri("old-marked")], await Page(ChannelView.In));
        Assert.Null(await Store.VectorAsync(Uri("old"), Ct));
        Assert.Null(await Store.VectorAsync(Uri("old-unmarked"), Ct));
        Assert.Single(await Store.ExamplesAsync(Ct));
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
        await using var clear = source.CreateCommand("truncate listening_state, account_tallies, channels, scored_posts, channel_posts, channel_marks");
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
