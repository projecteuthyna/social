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
        await using var clear = source.CreateCommand("truncate follow_list, feed_entries, feed_signals, listening_state");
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
