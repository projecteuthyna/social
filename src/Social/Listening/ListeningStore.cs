using Npgsql;
using Social.Storage;

namespace Social.Listening;

/// <summary>An account on the follow list. <paramref name="Kind"/> is one of <see cref="AccountKinds.All"/>.</summary>
public sealed record Followed(string Did, string Handle, string? Name, DateTimeOffset AddedAt, string Kind = AccountKinds.Other);

/// <summary>
/// What kind of account a followed account is. The kind decides whether the
/// scoring applies: a member of Congress or one of its committees is on the
/// feed for who it is, whatever a post of its says, and every other kind is
/// there for what its posts say.
/// </summary>
public static class AccountKinds
{
    public const string Member = "member";
    public const string Committee = "committee";
    public const string News = "news";
    public const string Organisation = "organisation";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Member, Committee, News, Organisation, Other];

    /// <summary>The kinds whose posts are always on the feed: nothing of theirs is left out, whatever its score.</summary>
    public static readonly IReadOnlyList<string> AlwaysIn = [Member, Committee];

    public static bool Scored(string kind) => !AlwaysIn.Contains(kind);
}

/// <summary>
/// A post on the feed: a pointer, with no text. <paramref name="ActorDid"/> is
/// the account on the follow list that put it there, by posting it or by
/// reposting it; for a repost, <paramref name="RepostUri"/> is the repost's own address.
/// </summary>
public sealed record FeedEntry(long Id, string PostUri, string PostDid, string ActorDid, string? RepostUri, long AtUs);

/// <summary>
/// One thing a viewer of the feed did with a post, as Bluesky's app reported
/// it: asked for more like it or less, saw it, opened it, liked it and so on.
/// <paramref name="Event"/> is Bluesky's name for it, such as requestMore, and
/// <paramref name="View"/> is where the app says it happened, feed or thread, when it says.
/// </summary>
public sealed record FeedSignal(string ViewerDid, string PostUri, string Event, string? View, DateTimeOffset At);

/// <summary>Which of the signals Bluesky's app reports say something about whether a post belongs on the feed.</summary>
public static class ListeningSignals
{
    public const string More = "requestMore";
    public const string Less = "requestLess";

    /// <summary>
    /// A mark taken back, in the Social Desk: the post is no example either way,
    /// whatever was chosen or done with it before. Bluesky's app never sends it.
    /// </summary>
    public const string Cleared = "markCleared";

    /// <summary>What a viewer chose for a post: the latest decides, whatever else they did with the post.</summary>
    public static readonly IReadOnlySet<string> Asked = new HashSet<string>(StringComparer.Ordinal) { More, Less, Cleared };

    /// <summary>Every signal that makes a post an example.</summary>
    public static readonly IReadOnlySet<string> Teaching = new HashSet<string>(StringComparer.Ordinal)
    {
        More, Less, Cleared, "interactionLike", "interactionRepost", "interactionReply", "interactionQuote", "interactionShare",
    };
}

/// <summary>
/// What the scoring made of a post. <paramref name="Vector"/> is the post's
/// words as the embedding model's numbers, and null when there was nothing to
/// read: the post was gone, or had no words. <paramref name="Score"/> is above
/// zero when the post is more like what the feed is for than like what it isn't.
/// </summary>
public sealed record PostScore(string PostUri, string Model, float[]? Vector, float? Score, DateTimeOffset At);

/// <summary>A post a viewer's signal says belongs on the feed, or doesn't, with its vector.</summary>
public sealed record Example(string PostUri, bool More, float[] Vector, DateTimeOffset At);

/// <param name="Waiting">Posts on the feed with no score yet.</param>
/// <param name="Scored">Posts on the feed with a score.</param>
/// <param name="Below">Of those, the ones under the line that an account of a scored kind put on the feed.</param>
/// <param name="Unread">Posts with nothing to score: gone, or without words.</param>
public sealed record ScoreCounts(long Waiting, long Scored, long Below, long Unread);

/// <summary>Which of the feed's posts the Social Desk shows.</summary>
public enum DeskView
{
    /// <summary>The posts the feed keeps: every post but the ones the scoring leaves out.</summary>
    Kept,

    /// <summary>The posts the scoring leaves out: what Euthyna Not shows.</summary>
    LeftOut,

    /// <summary>The posts scored close to the line, either side, from accounts the scoring applies to.</summary>
    Borderline,
}

/// <summary>How many posts a view of the desk holds, and how many of them nobody has marked.</summary>
public sealed record ViewCount(long All, long Unmarked);

public sealed record DeskCounts(ViewCount Kept, ViewCount LeftOut, ViewCount Borderline);

/// <summary>
/// What listening keeps: the follow list, the feed's entries, the viewers'
/// signals, and the reader's place in the stream.
/// </summary>
public interface IListeningStore
{
    /// <summary>Makes the tables, if they aren't there. Safe to call again.</summary>
    Task PrepareAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Followed>> FollowsAsync(CancellationToken cancellationToken);

    /// <summary>Adds accounts, and returns the ones that weren't already there.</summary>
    Task<IReadOnlyList<Followed>> FollowAsync(IReadOnlyCollection<Followed> accounts, CancellationToken cancellationToken);

    /// <summary>Sets the kind of accounts on the list. Returns the ones that were there.</summary>
    Task<IReadOnlyList<Followed>> SetKindAsync(IReadOnlyCollection<string> dids, string kind, CancellationToken cancellationToken);

    /// <summary>Takes accounts off, with what they put on the feed. Returns the ones that were there.</summary>
    Task<IReadOnlyList<string>> UnfollowAsync(IReadOnlyCollection<string> dids, CancellationToken cancellationToken);

    /// <summary>Adds a post to the feed. A post already on it stays where it is; false then.</summary>
    Task<bool> AddAsync(FeedEntry entry, CancellationToken cancellationToken);

    Task RemovePostAsync(string postUri, CancellationToken cancellationToken);

    Task RemoveRepostAsync(string repostUri, CancellationToken cancellationToken);

    /// <summary>
    /// Entries newest first, starting after the one at (<paramref name="beforeUs"/>, <paramref name="beforeId"/>) when given.
    /// With <paramref name="below"/>, only the posts scored under it that an account of a scored kind put there: what
    /// the scoring would leave out. With <paramref name="atLeast"/>, only the posts it would keep: the rest of the scored ones.
    /// With <paramref name="notBelow"/>, every post but the ones it would leave out: the feed with filtering on, which
    /// keeps a post that has no score yet.
    /// </summary>
    Task<IReadOnlyList<FeedEntry>> PageAsync(
        int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken, float? below = null, float? atLeast = null,
        float? notBelow = null);

    /// <summary>
    /// A page of one of the desk's views, newest first, starting after the entry at
    /// (<paramref name="beforeUs"/>, <paramref name="beforeId"/>) when given. A post is close to the line when its
    /// score is within <paramref name="margin"/> of it. With <paramref name="unmarkedOnly"/>, only the posts nobody has marked.
    /// </summary>
    Task<IReadOnlyList<FeedEntry>> DeskPageAsync(
        DeskView view, float line, float margin, bool unmarkedOnly, int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken);

    /// <summary>How many posts each of the desk's views holds.</summary>
    Task<DeskCounts> DeskCountsAsync(float line, float margin, CancellationToken cancellationToken);

    /// <summary>
    /// The mark each of these posts carries: <see cref="ListeningSignals.More"/> or <see cref="ListeningSignals.Less"/>,
    /// the latest chosen. A post nobody marked, or whose mark was taken back, isn't in the answer.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> MarksAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken);

    /// <summary>Drops entries older than <paramref name="olderThanUs"/>.</summary>
    Task TrimAsync(long olderThanUs, CancellationToken cancellationToken);

    Task<long> CountAsync(CancellationToken cancellationToken);

    /// <summary>The authors of the posts on the feed, which is who a deleted post on it can belong to.</summary>
    Task<IReadOnlyCollection<string>> PostAuthorsAsync(CancellationToken cancellationToken);

    /// <summary>Keeps signals, each as it came: nothing replaces an earlier one.</summary>
    Task SignalAsync(IReadOnlyCollection<FeedSignal> signals, CancellationToken cancellationToken);

    /// <summary>How many signals are kept, by event.</summary>
    Task<IReadOnlyDictionary<string, long>> SignalCountsAsync(CancellationToken cancellationToken);

    /// <summary>Posts on the feed that have no score yet, newest first.</summary>
    Task<IReadOnlyList<string>> UnscoredAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Keeps scores. A post scored before takes the new one.</summary>
    Task ScoreAsync(IReadOnlyCollection<PostScore> scores, CancellationToken cancellationToken);

    /// <summary>The scores of these posts, for the ones that have one.</summary>
    Task<IReadOnlyList<PostScore>> ScoresAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken);

    /// <summary>Every score in the order of its post's address, a batch at a time, starting after <paramref name="afterUri"/>.</summary>
    Task<IReadOnlyList<PostScore>> ScoresAfterAsync(string? afterUri, int limit, CancellationToken cancellationToken);

    Task<ScoreCounts> ScoreCountsAsync(float line, CancellationToken cancellationToken);

    /// <summary>
    /// The posts viewers' signals speak for, one for each post. "Show more" or
    /// "show less" decides, the later of them if there are both; without either,
    /// a like, repost, reply, quote or share says the post belongs.
    /// </summary>
    Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken);

    /// <summary>Drops the scores of posts that are neither on the feed nor an example.</summary>
    Task TrimScoresAsync(CancellationToken cancellationToken);

    /// <summary>What the feed is for, as it was last set: a JSON document, or null before it has been.</summary>
    Task<string?> TopicAsync(CancellationToken cancellationToken);

    Task SaveTopicAsync(string doc, CancellationToken cancellationToken);

    /// <summary>The reader's place in the stream, in Jetstream's microseconds; null before it has one.</summary>
    Task<long?> CursorAsync(CancellationToken cancellationToken);

    Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken);
}

/// <summary>Kept in the process: for tests and a laptop. A restart forgets it.</summary>
public sealed class InMemoryListeningStore : IListeningStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Followed> follows = [];
    private readonly List<FeedEntry> entries = [];
    private readonly List<FeedSignal> signals = [];
    private readonly Dictionary<string, PostScore> scores = new(StringComparer.Ordinal);
    private string? topic;
    private long nextId = 1;
    private long? cursor;

    public Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<Followed>> FollowsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<Followed>>([.. follows.Values.OrderBy(f => f.Handle, StringComparer.OrdinalIgnoreCase)]);
        }
    }

    public Task<IReadOnlyList<Followed>> FollowAsync(IReadOnlyCollection<Followed> accounts, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<Followed>>([.. accounts.Where(a => follows.TryAdd(a.Did, a))]);
        }
    }

    public Task<IReadOnlyList<Followed>> SetKindAsync(IReadOnlyCollection<string> dids, string kind, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var changed = new List<Followed>();
            foreach (var did in dids.Distinct().Where(follows.ContainsKey))
            {
                changed.Add(follows[did] = follows[did] with { Kind = kind });
            }
            return Task.FromResult<IReadOnlyList<Followed>>(changed);
        }
    }

    private bool LeftOut(FeedEntry entry, float line) =>
        scores.GetValueOrDefault(entry.PostUri)?.Score is { } score && score < line
        && AccountKinds.Scored(follows.GetValueOrDefault(entry.ActorDid)?.Kind ?? AccountKinds.Other);

    public Task<IReadOnlyList<string>> UnfollowAsync(IReadOnlyCollection<string> dids, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var removed = dids.Where(follows.Remove).ToList();
            entries.RemoveAll(e => removed.Contains(e.ActorDid));
            return Task.FromResult<IReadOnlyList<string>>(removed);
        }
    }

    public Task<bool> AddAsync(FeedEntry entry, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (entries.Any(e => e.PostUri == entry.PostUri || (entry.RepostUri is not null && e.RepostUri == entry.RepostUri)))
            {
                return Task.FromResult(false);
            }
            entries.Add(entry with { Id = nextId++ });
            return Task.FromResult(true);
        }
    }

    public Task RemovePostAsync(string postUri, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            entries.RemoveAll(e => e.PostUri == postUri);
        }
        return Task.CompletedTask;
    }

    public Task RemoveRepostAsync(string repostUri, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            entries.RemoveAll(e => e.RepostUri == repostUri);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeedEntry>> PageAsync(
        int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken, float? below = null, float? atLeast = null,
        float? notBelow = null)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<FeedEntry>>([.. entries
                .Where(e => below is not { } line || LeftOut(e, line))
                .Where(e => notBelow is not { } line || !LeftOut(e, line))
                .Where(e => atLeast is not { } line || (scores.GetValueOrDefault(e.PostUri)?.Score is not null && !LeftOut(e, line)))
                .Where(e => beforeUs is not { } us || e.AtUs < us || (e.AtUs == us && e.Id < (beforeId ?? long.MaxValue)))
                .OrderByDescending(e => e.AtUs).ThenByDescending(e => e.Id).Take(limit)]);
        }
    }

    private string? Mark(string postUri) => signals
        .Select((signal, order) => (signal, order))
        .Where(s => s.signal.PostUri == postUri && ListeningSignals.Asked.Contains(s.signal.Event))
        .OrderByDescending(s => s.signal.At).ThenByDescending(s => s.order)
        .Select(s => s.signal.Event).FirstOrDefault() is { } latest && latest != ListeningSignals.Cleared ? latest : null;

    private bool In(DeskView view, FeedEntry entry, float line, float margin) => view switch
    {
        DeskView.Kept => !LeftOut(entry, line),
        DeskView.LeftOut => LeftOut(entry, line),
        _ => scores.GetValueOrDefault(entry.PostUri)?.Score is { } score && Math.Abs(score - line) <= margin
            && AccountKinds.Scored(follows.GetValueOrDefault(entry.ActorDid)?.Kind ?? AccountKinds.Other),
    };

    public Task<IReadOnlyList<FeedEntry>> DeskPageAsync(
        DeskView view, float line, float margin, bool unmarkedOnly, int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<FeedEntry>>([.. entries
                .Where(e => In(view, e, line, margin) && (!unmarkedOnly || Mark(e.PostUri) is null))
                .Where(e => beforeUs is not { } us || e.AtUs < us || (e.AtUs == us && e.Id < (beforeId ?? long.MaxValue)))
                .OrderByDescending(e => e.AtUs).ThenByDescending(e => e.Id).Take(limit)]);
        }
    }

    public Task<DeskCounts> DeskCountsAsync(float line, float margin, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ViewCount Count(DeskView view)
            {
                var inView = entries.Where(e => In(view, e, line, margin)).ToList();
                return new ViewCount(inView.Count, inView.Count(e => Mark(e.PostUri) is null));
            }
            return Task.FromResult(new DeskCounts(Count(DeskView.Kept), Count(DeskView.LeftOut), Count(DeskView.Borderline)));
        }
    }

    public Task<IReadOnlyDictionary<string, string>> MarksAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>>(postUris.Distinct()
                .Select(u => (Uri: u, Mark: Mark(u))).Where(m => m.Mark is not null)
                .ToDictionary(m => m.Uri, m => m.Mark!, StringComparer.Ordinal));
        }
    }

    public Task TrimAsync(long olderThanUs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            entries.RemoveAll(e => e.AtUs < olderThanUs);
        }
        return Task.CompletedTask;
    }

    public Task<long> CountAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult((long)entries.Count);
        }
    }

    public Task<IReadOnlyCollection<string>> PostAuthorsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyCollection<string>>([.. entries.Select(e => e.PostDid).Distinct()]);
        }
    }

    public Task SignalAsync(IReadOnlyCollection<FeedSignal> given, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            signals.AddRange(given);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, long>> SignalCountsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, long>>(
                signals.GroupBy(s => s.Event).ToDictionary(g => g.Key, g => (long)g.Count()));
        }
    }

    public Task<IReadOnlyList<string>> UnscoredAsync(int limit, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. entries
                .Where(e => !scores.ContainsKey(e.PostUri))
                .OrderByDescending(e => e.AtUs).ThenByDescending(e => e.Id).Select(e => e.PostUri).Take(limit)]);
        }
    }

    public Task ScoreAsync(IReadOnlyCollection<PostScore> given, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var score in given)
            {
                scores[score.PostUri] = score;
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PostScore>> ScoresAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<PostScore>>([.. postUris.Distinct().Where(scores.ContainsKey).Select(u => scores[u])]);
        }
    }

    public Task<IReadOnlyList<PostScore>> ScoresAfterAsync(string? afterUri, int limit, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<PostScore>>([.. scores.Values
                .Where(s => afterUri is null || string.CompareOrdinal(s.PostUri, afterUri) > 0)
                .OrderBy(s => s.PostUri, StringComparer.Ordinal).Take(limit)]);
        }
    }

    public Task<ScoreCounts> ScoreCountsAsync(float line, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var found = entries.Select(e => scores.GetValueOrDefault(e.PostUri)).ToList();
            return Task.FromResult(new ScoreCounts(
                found.Count(s => s is null), found.Count(s => s?.Score is not null),
                entries.Count(e => LeftOut(e, line)), found.Count(s => s is { Score: null })));
        }
    }

    public Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<Example>>([.. signals
                .Select((signal, order) => (signal, order))
                .Where(s => ListeningSignals.Teaching.Contains(s.signal.Event))
                .GroupBy(s => s.signal.PostUri)
                .Select(g => g
                    .OrderByDescending(s => ListeningSignals.Asked.Contains(s.signal.Event))
                    .ThenByDescending(s => s.signal.At).ThenByDescending(s => s.order).First().signal)
                .Where(s => s.Event != ListeningSignals.Cleared && scores.GetValueOrDefault(s.PostUri)?.Vector is not null)
                .Select(s => new Example(s.PostUri, s.Event != ListeningSignals.Less, scores[s.PostUri].Vector!, s.At))
                .OrderBy(e => e.PostUri, StringComparer.Ordinal)]);
        }
    }

    public Task TrimScoresAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var kept = entries.Select(e => e.PostUri)
                .Concat(signals.Where(s => ListeningSignals.Teaching.Contains(s.Event)).Select(s => s.PostUri))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var gone in scores.Keys.Where(u => !kept.Contains(u)).ToList())
            {
                scores.Remove(gone);
            }
        }
        return Task.CompletedTask;
    }

    public Task<string?> TopicAsync(CancellationToken cancellationToken) => Task.FromResult(topic);

    public Task SaveTopicAsync(string doc, CancellationToken cancellationToken)
    {
        topic = doc;
        return Task.CompletedTask;
    }

    public Task<long?> CursorAsync(CancellationToken cancellationToken) => Task.FromResult(cursor);

    public Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken)
    {
        cursor = cursorUs;
        return Task.CompletedTask;
    }
}

/// <summary>Kept in Postgres, beside the outbox.</summary>
public sealed class PostgresListeningStore(NpgsqlDataSource database) : IListeningStore
{
    private const string Cursor = "jetstream_cursor_us";

    public Task PrepareAsync(CancellationToken cancellationToken) => PostgresSchema.PrepareAsync(database, cancellationToken);

    public async Task<IReadOnlyList<Followed>> FollowsAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select did, handle, name, added_at, kind from follow_list order by lower(handle)");
        return await ReadFollowsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<Followed>> FollowAsync(IReadOnlyCollection<Followed> accounts, CancellationToken cancellationToken)
    {
        if (accounts.Count == 0)
        {
            return [];
        }
        await using var command = database.CreateCommand(
            """
            insert into follow_list (did, handle, name, added_at, kind)
            select * from unnest($1::text[], $2::text[], $3::text[], $4::timestamptz[], $5::text[])
            on conflict (did) do nothing
            returning did, handle, name, added_at, kind
            """);
        command.Parameters.AddWithValue(accounts.Select(a => a.Did).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.Handle).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.Name).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.AddedAt.UtcDateTime).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.Kind).ToArray());
        return await ReadFollowsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<Followed>> SetKindAsync(IReadOnlyCollection<string> dids, string kind, CancellationToken cancellationToken)
    {
        if (dids.Count == 0)
        {
            return [];
        }
        await using var command = database.CreateCommand(
            "update follow_list set kind = $2 where did = any($1) returning did, handle, name, added_at, kind");
        command.Parameters.AddWithValue(dids.ToArray());
        command.Parameters.AddWithValue(kind);
        return await ReadFollowsAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<Followed>> ReadFollowsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<Followed>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new Followed(
                reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero), reader.GetString(4)));
        }
        return found;
    }

    public async Task<IReadOnlyList<string>> UnfollowAsync(IReadOnlyCollection<string> dids, CancellationToken cancellationToken)
    {
        if (dids.Count == 0)
        {
            return [];
        }
        await using var batch = database.CreateBatch();
        var entries = new NpgsqlBatchCommand("delete from feed_entries where actor_did = any($1)");
        entries.Parameters.AddWithValue(dids.ToArray());
        var follows = new NpgsqlBatchCommand("delete from follow_list where did = any($1) returning did");
        follows.Parameters.AddWithValue(dids.ToArray());
        batch.BatchCommands.Add(entries);
        batch.BatchCommands.Add(follows);
        var removed = new List<string>();
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            removed.Add(reader.GetString(0));
        }
        return removed;
    }

    public async Task<bool> AddAsync(FeedEntry entry, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            insert into feed_entries (post_uri, post_did, actor_did, repost_uri, at_us)
            values ($1, $2, $3, $4, $5) on conflict do nothing
            """);
        command.Parameters.AddWithValue(entry.PostUri);
        command.Parameters.AddWithValue(entry.PostDid);
        command.Parameters.AddWithValue(entry.ActorDid);
        command.Parameters.AddWithValue((object?)entry.RepostUri ?? DBNull.Value);
        command.Parameters.AddWithValue(entry.AtUs);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public Task RemovePostAsync(string postUri, CancellationToken cancellationToken) =>
        RunAsync("delete from feed_entries where post_uri = $1", postUri, cancellationToken);

    public Task RemoveRepostAsync(string repostUri, CancellationToken cancellationToken) =>
        RunAsync("delete from feed_entries where repost_uri = $1", repostUri, cancellationToken);

    public Task TrimAsync(long olderThanUs, CancellationToken cancellationToken) =>
        RunAsync("delete from feed_entries where at_us < $1", olderThanUs, cancellationToken);

    private async Task RunAsync(string sql, object value, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(sql);
        command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FeedEntry>> PageAsync(
        int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken, float? below = null, float? atLeast = null,
        float? notBelow = null)
    {
        await using var command = database.CreateCommand(
            """
            select e.id, e.post_uri, e.post_did, e.actor_did, e.repost_uri, e.at_us from feed_entries e
            where ($1::bigint is null or (e.at_us, e.id) < ($1, $2))
              and ($4::real is null or (
                    exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score < $4)
                    and not exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($6))))
              and ($5::real is null or exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score is not null
                    and (p.score >= $5 or exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($6)))))
              and ($7::real is null or not exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score < $7)
                    or exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($6)))
            order by e.at_us desc, e.id desc limit $3
            """);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = (object?)beforeUs ?? DBNull.Value });
        command.Parameters.AddWithValue(beforeId ?? long.MaxValue);
        command.Parameters.AddWithValue(limit);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Real, Value = (object?)below ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Real, Value = (object?)atLeast ?? DBNull.Value });
        command.Parameters.AddWithValue(AccountKinds.AlwaysIn.ToArray());
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Real, Value = (object?)notBelow ?? DBNull.Value });
        var found = new List<FeedEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new FeedEntry(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5)));
        }
        return found;
    }

    public async Task<long> CountAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select count(*) from feed_entries");
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyCollection<string>> PostAuthorsAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select distinct post_did from feed_entries");
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetString(0));
        }
        return found;
    }

    /// <summary>Whether entry e is in a view ($1), by the line ($2) and the margin ($3); $4 is the kinds always in.</summary>
    private const string InView =
        """
        (case $1
           when 0 then not exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score < $2)
                    or exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($4))
           when 1 then exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score < $2)
                    and not exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($4))
           else exists (select 1 from post_scores p where p.post_uri = e.post_uri and p.score between $2 - $3 and $2 + $3)
                    and not exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($4))
         end)
        """;

    /// <summary>Whether nobody has marked entry e: $5 is what a viewer can choose, $6 a mark taken back.</summary>
    private const string Unmarked =
        """
        coalesce((select s.event from feed_signals s where s.post_uri = e.post_uri and s.event = any($5)
                  order by s.at desc, s.id desc limit 1), $6) = $6
        """;

    private static void ViewParameters(NpgsqlCommand command, DeskView view, float line, float margin)
    {
        command.Parameters.AddWithValue((int)view);
        command.Parameters.AddWithValue(line);
        command.Parameters.AddWithValue(margin);
        command.Parameters.AddWithValue(AccountKinds.AlwaysIn.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Asked.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Cleared);
    }

    public async Task<IReadOnlyList<FeedEntry>> DeskPageAsync(
        DeskView view, float line, float margin, bool unmarkedOnly, int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            $"""
            select e.id, e.post_uri, e.post_did, e.actor_did, e.repost_uri, e.at_us from feed_entries e
            where {InView} and (not $7 or {Unmarked})
              and ($8::bigint is null or (e.at_us, e.id) < ($8, $9))
            order by e.at_us desc, e.id desc limit $10
            """);
        ViewParameters(command, view, line, margin);
        command.Parameters.AddWithValue(unmarkedOnly);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = (object?)beforeUs ?? DBNull.Value });
        command.Parameters.AddWithValue(beforeId ?? long.MaxValue);
        command.Parameters.AddWithValue(limit);
        var found = new List<FeedEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new FeedEntry(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5)));
        }
        return found;
    }

    public async Task<DeskCounts> DeskCountsAsync(float line, float margin, CancellationToken cancellationToken)
    {
        var counts = new List<ViewCount>();
        foreach (var view in new[] { DeskView.Kept, DeskView.LeftOut, DeskView.Borderline })
        {
            await using var command = database.CreateCommand(
                $"select count(*), count(*) filter (where {Unmarked}) from feed_entries e where {InView}");
            ViewParameters(command, view, line, margin);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            counts.Add(new ViewCount(reader.GetInt64(0), reader.GetInt64(1)));
        }
        return new DeskCounts(counts[0], counts[1], counts[2]);
    }

    public async Task<IReadOnlyDictionary<string, string>> MarksAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        var marks = new Dictionary<string, string>(StringComparer.Ordinal);
        if (postUris.Count == 0)
        {
            return marks;
        }
        await using var command = database.CreateCommand(
            """
            select post_uri, event from (
                select distinct on (post_uri) post_uri, event from feed_signals
                where post_uri = any($1) and event = any($2)
                order by post_uri, at desc, id desc) latest
            where event <> $3
            """);
        command.Parameters.AddWithValue(postUris.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Asked.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Cleared);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            marks[reader.GetString(0)] = reader.GetString(1);
        }
        return marks;
    }

    public async Task SignalAsync(IReadOnlyCollection<FeedSignal> signals, CancellationToken cancellationToken)
    {
        if (signals.Count == 0)
        {
            return;
        }
        await using var command = database.CreateCommand(
            """
            insert into feed_signals (viewer_did, post_uri, event, view, at)
            select * from unnest($1::text[], $2::text[], $3::text[], $4::text[], $5::timestamptz[])
            """);
        command.Parameters.AddWithValue(signals.Select(s => s.ViewerDid).ToArray());
        command.Parameters.AddWithValue(signals.Select(s => s.PostUri).ToArray());
        command.Parameters.AddWithValue(signals.Select(s => s.Event).ToArray());
        command.Parameters.AddWithValue(signals.Select(s => s.View).ToArray());
        command.Parameters.AddWithValue(signals.Select(s => s.At.UtcDateTime).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, long>> SignalCountsAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select event, count(*) from feed_signals group by event");
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[reader.GetString(0)] = reader.GetInt64(1);
        }
        return counts;
    }

    public async Task<IReadOnlyList<string>> UnscoredAsync(int limit, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select e.post_uri from feed_entries e
            where not exists (select 1 from post_scores p where p.post_uri = e.post_uri)
            order by e.at_us desc, e.id desc limit $1
            """);
        command.Parameters.AddWithValue(limit);
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetString(0));
        }
        return found;
    }

    public async Task ScoreAsync(IReadOnlyCollection<PostScore> scores, CancellationToken cancellationToken)
    {
        if (scores.Count == 0)
        {
            return;
        }
        // A row for each post: an array of vectors can't have gaps, and a post without words has none.
        await using var batch = database.CreateBatch();
        foreach (var score in scores)
        {
            var one = new NpgsqlBatchCommand(
                """
                insert into post_scores (post_uri, model, vector, score, at) values ($1, $2, $3, $4, $5)
                on conflict (post_uri) do update set model = excluded.model, vector = excluded.vector, score = excluded.score, at = excluded.at
                """);
            one.Parameters.AddWithValue(score.PostUri);
            one.Parameters.AddWithValue(score.Model);
            one.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Real, Value = (object?)score.Vector ?? DBNull.Value,
            });
            one.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Real, Value = (object?)score.Score ?? DBNull.Value });
            one.Parameters.AddWithValue(score.At.UtcDateTime);
            batch.BatchCommands.Add(one);
        }
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PostScore>> ScoresAsync(IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        if (postUris.Count == 0)
        {
            return [];
        }
        await using var command = database.CreateCommand("select post_uri, model, vector, score, at from post_scores where post_uri = any($1)");
        command.Parameters.AddWithValue(postUris.ToArray());
        return await ReadScoresAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<PostScore>> ScoresAfterAsync(string? afterUri, int limit, CancellationToken cancellationToken)
    {
        // "C" so the order is by bytes, the same whatever the database's own collation.
        await using var command = database.CreateCommand(
            """
            select post_uri, model, vector, score, at from post_scores
            where $1::text is null or post_uri collate "C" > $1
            order by post_uri collate "C" limit $2
            """);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)afterUri ?? DBNull.Value });
        command.Parameters.AddWithValue(limit);
        return await ReadScoresAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<PostScore>> ReadScoresAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<PostScore>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PostScore(
                reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<float[]>(2),
                reader.IsDBNull(3) ? null : reader.GetFloat(3), new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero)));
        }
        return found;
    }

    public async Task<ScoreCounts> ScoreCountsAsync(float line, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select count(*) filter (where p.post_uri is null), count(*) filter (where p.score is not null),
                   count(*) filter (where p.score < $1 and not exists (select 1 from follow_list f where f.did = e.actor_did and f.kind = any($2))),
                   count(*) filter (where p.post_uri is not null and p.score is null)
            from feed_entries e left join post_scores p on p.post_uri = e.post_uri
            """);
        command.Parameters.AddWithValue(line);
        command.Parameters.AddWithValue(AccountKinds.AlwaysIn.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ScoreCounts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public async Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select post_uri, event <> $2, vector, at from (
                select distinct on (s.post_uri) s.post_uri, s.event, p.vector, s.at
                from feed_signals s join post_scores p on p.post_uri = s.post_uri
                where s.event = any($1) and p.vector is not null
                order by s.post_uri, (s.event = any($3)) desc, s.at desc, s.id desc) latest
            where event <> $4
            """);
        command.Parameters.AddWithValue(ListeningSignals.Teaching.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Less);
        command.Parameters.AddWithValue(ListeningSignals.Asked.ToArray());
        command.Parameters.AddWithValue(ListeningSignals.Cleared);
        var found = new List<Example>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new Example(
                reader.GetString(0), reader.GetBoolean(1), reader.GetFieldValue<float[]>(2), new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero)));
        }
        return found;
    }

    public async Task TrimScoresAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            delete from post_scores p
            where not exists (select 1 from feed_entries e where e.post_uri = p.post_uri)
              and not exists (select 1 from feed_signals s where s.post_uri = p.post_uri and s.event = any($1))
            """);
        command.Parameters.AddWithValue(ListeningSignals.Teaching.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> TopicAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select doc::text from feed_topic where id = 1");
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task SaveTopicAsync(string doc, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "insert into feed_topic (id, doc) values (1, $1::jsonb) on conflict (id) do update set doc = excluded.doc");
        command.Parameters.AddWithValue(doc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long?> CursorAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select value from listening_state where name = $1");
        command.Parameters.AddWithValue(Cursor);
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    public async Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "insert into listening_state (name, value) values ($1, $2) on conflict (name) do update set value = excluded.value");
        command.Parameters.AddWithValue(Cursor);
        command.Parameters.AddWithValue(cursorUs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
