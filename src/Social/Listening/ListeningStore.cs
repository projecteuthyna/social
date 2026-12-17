using Npgsql;
using NpgsqlTypes;
using Social.Storage;

namespace Social.Listening;

/// <summary>A channel as it is kept: its key, its name, and its definition as a JSON document.</summary>
public sealed record ChannelDoc(string Key, string Name, string Doc);

/// <summary>What the scoring made of a post for one channel. See <see cref="Verdict"/>.</summary>
public sealed record ChannelScore(string Channel, float Score, float Closeness);

/// <summary>
/// A post the scoring read that came within reach of a channel: its address,
/// who wrote it, why it was scored (one of <see cref="GateReasons"/>), its
/// words as the embedding model's numbers, and what each channel it came near
/// made of it. Never its words.
/// </summary>
public sealed record ScoredPost(
    string PostUri, string AuthorDid, long AtUs, string Why, string Model, float[] Vector, IReadOnlyList<ChannelScore> Channels);

/// <summary>A post in a channel, or kept beside it: a pointer, with no text.</summary>
public sealed record ChannelPost(string Channel, string PostUri, string AuthorDid, long AtUs, string Why, float Score, float Closeness);

/// <summary>What a person or an agent said of a post in a channel. <paramref name="Mark"/> is one of <see cref="Marks"/>.</summary>
public sealed record ChannelMark(string Channel, string PostUri, string Mark, string By, DateTimeOffset At);

public static class Marks
{
    /// <summary>The post belongs in the channel.</summary>
    public const string More = "more";

    /// <summary>The post doesn't belong in the channel.</summary>
    public const string Less = "less";

    /// <summary>A mark taken back: the post is no example either way.</summary>
    public const string None = "none";
}

/// <summary>A post someone marked for a channel, with its vector: an example of what belongs there, or of what doesn't.</summary>
public sealed record Example(string Channel, string PostUri, bool More, float[] Vector, DateTimeOffset At);

/// <summary>Which of a channel's posts are asked for.</summary>
public enum ChannelView
{
    /// <summary>The posts in the channel.</summary>
    In,

    /// <summary>The posts that just missed it.</summary>
    Outside,
}

/// <summary>
/// What a post has to clear to be in a channel: its score at or over
/// <paramref name="Line"/>, and its closeness at or over <paramref name="MinCloseness"/>.
/// A post short of either by no more than <paramref name="Margin"/> is just outside.
/// </summary>
public readonly record struct Bar(float Line, float MinCloseness, float Margin)
{
    /// <summary>How far over the bar a post is; under zero, how far short.</summary>
    public float Over(float score, float closeness) => Math.Min(score - Line, closeness - MinCloseness);

    public bool In(float score, float closeness) => Over(score, closeness) >= 0;

    public bool JustOutside(float score, float closeness) => Over(score, closeness) is < 0 and var over && over >= -Margin;
}

/// <summary>How many posts a view holds, and how many of them nobody has marked.</summary>
public sealed record ViewCount(long All, long Unmarked);

public sealed record ChannelCounts(ViewCount In, ViewCount Outside);

/// <summary>
/// What listening keeps: the reader's place in the stream, the accounts'
/// tallies, the channels, the posts that came within reach of one, and the
/// marks people made.
/// </summary>
public interface IListeningStore
{
    /// <summary>Makes the tables, if they aren't there. Safe to call again.</summary>
    Task PrepareAsync(CancellationToken cancellationToken);

    /// <summary>The reader's place in the stream, in Jetstream's microseconds; null before it has one.</summary>
    Task<long?> CursorAsync(CancellationToken cancellationToken);

    Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken);

    /// <summary>Every account's tally as last saved, with when the counting began and the last event counted.</summary>
    Task<(IReadOnlyList<(string Did, Tally Tally)> Tallies, long SinceUs, long ThroughUs)> TalliesAsync(CancellationToken cancellationToken);

    /// <summary>Saves the tallies that changed and drops the ones forgotten, with the last event counted, all or nothing.</summary>
    Task SaveTalliesAsync(TallyChanges changes, long sinceUs, long throughUs, CancellationToken cancellationToken);

    Task<IReadOnlyList<ChannelDoc>> ChannelsAsync(CancellationToken cancellationToken);

    /// <summary>Keeps a channel. One with the same key takes the new name and definition.</summary>
    Task SaveChannelAsync(ChannelDoc channel, CancellationToken cancellationToken);

    /// <summary>Keeps scored posts. A post kept before takes the new scores.</summary>
    Task KeepAsync(IReadOnlyCollection<ScoredPost> posts, CancellationToken cancellationToken);

    /// <summary>
    /// A page of a channel's posts, newest first, starting after the one at
    /// (<paramref name="beforeUs"/>, <paramref name="beforeUri"/>) when given. With <paramref name="unmarkedOnly"/>,
    /// only the posts nobody has marked.
    /// </summary>
    Task<IReadOnlyList<ChannelPost>> PageAsync(
        string channel, ChannelView view, Bar bar, bool unmarkedOnly, int limit, long? beforeUs, string? beforeUri,
        CancellationToken cancellationToken);

    Task<ChannelCounts> CountsAsync(string channel, Bar bar, CancellationToken cancellationToken);

    /// <summary>A post as a channel holds it, or null when it doesn't.</summary>
    Task<ChannelPost?> PostAsync(string channel, string postUri, CancellationToken cancellationToken);

    /// <summary>A kept post's vector, or null when the post isn't kept.</summary>
    Task<float[]?> VectorAsync(string postUri, CancellationToken cancellationToken);

    /// <summary>Keeps a mark as it came: nothing replaces an earlier one, and the latest for a post decides.</summary>
    Task MarkAsync(ChannelMark mark, CancellationToken cancellationToken);

    /// <summary>
    /// The mark each of these posts carries in a channel: <see cref="Marks.More"/> or <see cref="Marks.Less"/>.
    /// A post nobody marked, or whose mark was taken back, isn't in the answer.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> MarksAsync(string channel, IReadOnlyCollection<string> postUris, CancellationToken cancellationToken);

    /// <summary>The marked posts of every channel, with their vectors.</summary>
    Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken);

    /// <summary>A channel's kept posts with their vectors, in the order of their addresses, a batch at a time, starting after <paramref name="afterUri"/>.</summary>
    Task<IReadOnlyList<(string PostUri, float[] Vector)>> KeptAfterAsync(string channel, string? afterUri, int limit, CancellationToken cancellationToken);

    /// <summary>Gives a channel's kept posts new scores.</summary>
    Task RescoreAsync(string channel, IReadOnlyCollection<(string PostUri, float Score, float Closeness)> scores, CancellationToken cancellationToken);

    /// <summary>Drops the posts older than <paramref name="olderThanUs"/> that nobody has marked.</summary>
    Task TrimAsync(long olderThanUs, CancellationToken cancellationToken);
}

/// <summary>Kept in the process: for tests and a laptop. A restart forgets it.</summary>
public sealed class InMemoryListeningStore : IListeningStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Tally> tallies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChannelDoc> channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScoredPost> posts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Channel, string PostUri), (float Score, float Closeness)> held = [];
    private readonly List<ChannelMark> marks = [];
    private long? cursor;
    private long sinceUs, throughUs;

    public Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<long?> CursorAsync(CancellationToken cancellationToken) => Task.FromResult(cursor);

    public Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken)
    {
        cursor = cursorUs;
        return Task.CompletedTask;
    }

    public Task<(IReadOnlyList<(string Did, Tally Tally)> Tallies, long SinceUs, long ThroughUs)> TalliesAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<(IReadOnlyList<(string, Tally)>, long, long)>(([.. tallies.Select(t => (t.Key, t.Value))], sinceUs, throughUs));
        }
    }

    public Task SaveTalliesAsync(TallyChanges changes, long sinceUs, long throughUs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var did in changes.Forgotten)
            {
                tallies.Remove(did);
            }
            foreach (var (did, tally) in changes.Changed)
            {
                tallies[did] = tally;
            }
            (this.sinceUs, this.throughUs) = (sinceUs, throughUs);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChannelDoc>> ChannelsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ChannelDoc>>([.. channels.Values.OrderBy(c => c.Key, StringComparer.Ordinal)]);
        }
    }

    public Task SaveChannelAsync(ChannelDoc channel, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            channels[channel.Key] = channel;
        }
        return Task.CompletedTask;
    }

    public Task KeepAsync(IReadOnlyCollection<ScoredPost> scored, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var post in scored)
            {
                posts[post.PostUri] = post;
                foreach (var score in post.Channels)
                {
                    held[(score.Channel, post.PostUri)] = (score.Score, score.Closeness);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChannelPost>> PageAsync(
        string channel, ChannelView view, Bar bar, bool unmarkedOnly, int limit, long? beforeUs, string? beforeUri,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<ChannelPost>>([.. Viewed(channel, view, bar)
                .Where(p => !unmarkedOnly || Latest(channel, p.PostUri) is null)
                .Where(p => beforeUs is not { } us || p.AtUs < us || (p.AtUs == us && string.CompareOrdinal(p.PostUri, beforeUri) < 0))
                .OrderByDescending(p => p.AtUs).ThenByDescending(p => p.PostUri, StringComparer.Ordinal)
                .Take(limit)]);
        }
    }

    public Task<ChannelCounts> CountsAsync(string channel, Bar bar, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ViewCount Count(ChannelView view)
            {
                var all = Viewed(channel, view, bar).ToList();
                return new ViewCount(all.Count, all.Count(p => Latest(channel, p.PostUri) is null));
            }
            return Task.FromResult(new ChannelCounts(Count(ChannelView.In), Count(ChannelView.Outside)));
        }
    }

    public Task<ChannelPost?> PostAsync(string channel, string postUri, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(held.TryGetValue((channel, postUri), out var score) ? Post(channel, postUri, score) : null);
        }
    }

    public Task<float[]?> VectorAsync(string postUri, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(posts.GetValueOrDefault(postUri)?.Vector);
        }
    }

    public Task MarkAsync(ChannelMark mark, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            marks.Add(mark);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> MarksAsync(string channel, IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>>(postUris.Distinct()
                .Select(uri => (uri, mark: Latest(channel, uri)))
                .Where(m => m.mark is not null)
                .ToDictionary(m => m.uri, m => m.mark!, StringComparer.Ordinal));
        }
    }

    public Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<Example>>([.. marks
                .GroupBy(m => (m.Channel, m.PostUri))
                .Select(g => g.Last())
                .Where(m => m.Mark != Marks.None && posts.ContainsKey(m.PostUri))
                .Select(m => new Example(m.Channel, m.PostUri, m.Mark == Marks.More, posts[m.PostUri].Vector, m.At))
                .OrderBy(e => e.Channel, StringComparer.Ordinal).ThenBy(e => e.PostUri, StringComparer.Ordinal)]);
        }
    }

    public Task<IReadOnlyList<(string PostUri, float[] Vector)>> KeptAfterAsync(string channel, string? afterUri, int limit, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<(string, float[])>>([.. held.Keys
                .Where(k => k.Channel == channel && (afterUri is null || string.CompareOrdinal(k.PostUri, afterUri) > 0))
                .Select(k => k.PostUri).OrderBy(u => u, StringComparer.Ordinal).Take(limit)
                .Select(u => (u, posts[u].Vector))]);
        }
    }

    public Task RescoreAsync(string channel, IReadOnlyCollection<(string PostUri, float Score, float Closeness)> scores, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var (uri, score, closeness) in scores)
            {
                if (held.ContainsKey((channel, uri)))
                {
                    held[(channel, uri)] = (score, closeness);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task TrimAsync(long olderThanUs, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var key in held.Keys.Where(k => posts[k.PostUri].AtUs < olderThanUs && Latest(k.Channel, k.PostUri) is null).ToList())
            {
                held.Remove(key);
            }
            var kept = held.Keys.Select(k => k.PostUri).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in posts.Keys.Where(u => !kept.Contains(u)).ToList())
            {
                posts.Remove(gone);
            }
        }
        return Task.CompletedTask;
    }

    private IEnumerable<ChannelPost> Viewed(string channel, ChannelView view, Bar bar) => held
        .Where(h => h.Key.Channel == channel
            && (view == ChannelView.In ? bar.In(h.Value.Score, h.Value.Closeness) : bar.JustOutside(h.Value.Score, h.Value.Closeness)))
        .Select(h => Post(channel, h.Key.PostUri, h.Value));

    private ChannelPost Post(string channel, string postUri, (float Score, float Closeness) score)
    {
        var post = posts[postUri];
        return new ChannelPost(channel, postUri, post.AuthorDid, post.AtUs, post.Why, score.Score, score.Closeness);
    }

    /// <summary>The mark a post carries in a channel, or null when it has none or it was taken back.</summary>
    private string? Latest(string channel, string postUri) =>
        marks.LastOrDefault(m => m.Channel == channel && m.PostUri == postUri) is { Mark: not Marks.None } mark ? mark.Mark : null;
}

/// <summary>Kept in the service's Postgres database.</summary>
public sealed class PostgresListeningStore(NpgsqlDataSource database) : IListeningStore
{
    private const string Cursor = "jetstream_cursor_us";
    private const string TalliesSince = "tallies_since_us";
    private const string TalliesThrough = "tallies_through_us";
    private const int Batch = 5000;

    /// <summary>The latest mark a post carries in a channel, as SQL over a row <c>c</c> of channel_posts. Null when it has none.</summary>
    private const string LatestMark =
        "(select m.mark from channel_marks m where m.channel = c.channel and m.post_uri = c.post_uri order by m.id desc limit 1)";

    /// <summary>How far over the bar a row <c>c</c> of channel_posts is, with the line as $2 and the least closeness as $3.</summary>
    private const string Over = "least(c.score - $2, c.closeness - $3)";

    public Task PrepareAsync(CancellationToken cancellationToken) => PostgresSchema.PrepareAsync(database, cancellationToken);

    public async Task<long?> CursorAsync(CancellationToken cancellationToken) => await StateAsync(Cursor, cancellationToken);

    public async Task SaveCursorAsync(long cursorUs, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "insert into listening_state (name, value) values ($1, $2) on conflict (name) do update set value = excluded.value");
        command.Parameters.AddWithValue(Cursor);
        command.Parameters.AddWithValue(cursorUs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<long?> StateAsync(string name, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select value from listening_state where name = $1");
        command.Parameters.AddWithValue(name);
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    public async Task<(IReadOnlyList<(string Did, Tally Tally)> Tallies, long SinceUs, long ThroughUs)> TalliesAsync(CancellationToken cancellationToken)
    {
        var found = new List<(string, Tally)>();
        await using (var command = database.CreateCommand(
            "select did, posts, originals, linked, site, site_votes, responses, at_us from account_tallies"))
        {
            command.CommandTimeout = 300;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.Add((reader.GetString(0), new Tally(
                    reader.GetFloat(1), reader.GetFloat(2), reader.GetFloat(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetFloat(5), reader.GetFloat(6), reader.GetInt64(7))));
            }
        }
        return (found, await StateAsync(TalliesSince, cancellationToken) ?? 0, await StateAsync(TalliesThrough, cancellationToken) ?? 0);
    }

    public async Task SaveTalliesAsync(TallyChanges changes, long sinceUs, long throughUs, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var rows in changes.Changed.Chunk(Batch))
        {
            await using var upsert = new NpgsqlCommand(
                """
                insert into account_tallies (did, posts, originals, linked, site, site_votes, responses, at_us)
                select * from unnest($1::text[], $2::real[], $3::real[], $4::real[], $5::text[], $6::real[], $7::real[], $8::bigint[])
                on conflict (did) do update set
                    posts = excluded.posts, originals = excluded.originals, linked = excluded.linked, site = excluded.site,
                    site_votes = excluded.site_votes, responses = excluded.responses, at_us = excluded.at_us
                """, connection, transaction);
            upsert.Parameters.AddWithValue(rows.Select(r => r.Did).ToArray());
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.Posts).ToArray());
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.Originals).ToArray());
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.Linked).ToArray());
            upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = rows.Select(r => r.Tally.Site).ToArray() });
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.SiteVotes).ToArray());
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.Responses).ToArray());
            upsert.Parameters.AddWithValue(rows.Select(r => r.Tally.AtUs).ToArray());
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var dids in changes.Forgotten.Chunk(Batch))
        {
            await using var delete = new NpgsqlCommand("delete from account_tallies where did = any($1)", connection, transaction);
            delete.Parameters.AddWithValue(dids);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var state = new NpgsqlCommand(
            """
            insert into listening_state (name, value) values ($1, $2), ($3, $4)
            on conflict (name) do update set value = excluded.value
            """, connection, transaction))
        {
            state.Parameters.AddWithValue(TalliesSince);
            state.Parameters.AddWithValue(sinceUs);
            state.Parameters.AddWithValue(TalliesThrough);
            state.Parameters.AddWithValue(throughUs);
            await state.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelDoc>> ChannelsAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select key, name, doc::text from channels order by key");
        var found = new List<ChannelDoc>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new ChannelDoc(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return found;
    }

    public async Task SaveChannelAsync(ChannelDoc channel, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            insert into channels (key, name, doc) values ($1, $2, $3::jsonb)
            on conflict (key) do update set name = excluded.name, doc = excluded.doc
            """);
        command.Parameters.AddWithValue(channel.Key);
        command.Parameters.AddWithValue(channel.Name);
        command.Parameters.AddWithValue(channel.Doc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task KeepAsync(IReadOnlyCollection<ScoredPost> posts, CancellationToken cancellationToken)
    {
        if (posts.Count == 0)
        {
            return;
        }
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var post in posts)
        {
            var kept = new NpgsqlBatchCommand(
                """
                insert into scored_posts (post_uri, author_did, at_us, why, model, vector) values ($1, $2, $3, $4, $5, $6)
                on conflict (post_uri) do update set why = excluded.why, model = excluded.model, vector = excluded.vector
                """);
            kept.Parameters.AddWithValue(post.PostUri);
            kept.Parameters.AddWithValue(post.AuthorDid);
            kept.Parameters.AddWithValue(post.AtUs);
            kept.Parameters.AddWithValue(post.Why);
            kept.Parameters.AddWithValue(post.Model);
            kept.Parameters.AddWithValue(post.Vector);
            batch.BatchCommands.Add(kept);
            foreach (var score in post.Channels)
            {
                var held = new NpgsqlBatchCommand(
                    """
                    insert into channel_posts (channel, post_uri, at_us, score, closeness) values ($1, $2, $3, $4, $5)
                    on conflict (channel, post_uri) do update set score = excluded.score, closeness = excluded.closeness
                    """);
                held.Parameters.AddWithValue(score.Channel);
                held.Parameters.AddWithValue(post.PostUri);
                held.Parameters.AddWithValue(post.AtUs);
                held.Parameters.AddWithValue(score.Score);
                held.Parameters.AddWithValue(score.Closeness);
                batch.BatchCommands.Add(held);
            }
        }
        await batch.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelPost>> PageAsync(
        string channel, ChannelView view, Bar bar, bool unmarkedOnly, int limit, long? beforeUs, string? beforeUri,
        CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            $"""
            select c.channel, c.post_uri, s.author_did, c.at_us, s.why, c.score, c.closeness
            from channel_posts c join scored_posts s on s.post_uri = c.post_uri
            where c.channel = $1 and {Viewed(view)}
              and (not $5 or coalesce({LatestMark}, 'none') = 'none')
              and ($6::bigint is null or (c.at_us, c.post_uri) < ($6, $7))
            order by c.at_us desc, c.post_uri desc limit $8
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(bar.Line);
        command.Parameters.AddWithValue(bar.MinCloseness);
        command.Parameters.AddWithValue(bar.Margin);
        command.Parameters.AddWithValue(unmarkedOnly);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)beforeUs ?? DBNull.Value });
        command.Parameters.AddWithValue(beforeUri ?? "");
        command.Parameters.AddWithValue(limit);
        var found = new List<ChannelPost>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(Read(reader));
        }
        return found;
    }

    /// <summary>The rows of a view, with the margin as $4.</summary>
    private static string Viewed(ChannelView view) =>
        view == ChannelView.In ? $"{Over} >= 0 and $4::real is not null" : $"{Over} < 0 and {Over} >= -$4";

    private static ChannelPost Read(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetFloat(5), reader.GetFloat(6));

    public async Task<ChannelCounts> CountsAsync(string channel, Bar bar, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            $"""
            select count(*) filter (where {Over} >= 0),
                   count(*) filter (where {Over} >= 0 and coalesce({LatestMark}, 'none') = 'none'),
                   count(*) filter (where {Over} < 0 and {Over} >= -$4),
                   count(*) filter (where {Over} < 0 and {Over} >= -$4 and coalesce({LatestMark}, 'none') = 'none')
            from channel_posts c where c.channel = $1
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(bar.Line);
        command.Parameters.AddWithValue(bar.MinCloseness);
        command.Parameters.AddWithValue(bar.Margin);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ChannelCounts(new ViewCount(reader.GetInt64(0), reader.GetInt64(1)), new ViewCount(reader.GetInt64(2), reader.GetInt64(3)));
    }

    public async Task<ChannelPost?> PostAsync(string channel, string postUri, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select c.channel, c.post_uri, s.author_did, c.at_us, s.why, c.score, c.closeness
            from channel_posts c join scored_posts s on s.post_uri = c.post_uri
            where c.channel = $1 and c.post_uri = $2
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(postUri);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<float[]?> VectorAsync(string postUri, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select vector from scored_posts where post_uri = $1");
        command.Parameters.AddWithValue(postUri);
        return await command.ExecuteScalarAsync(cancellationToken) as float[];
    }

    public async Task MarkAsync(ChannelMark mark, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "insert into channel_marks (channel, post_uri, mark, by, at) values ($1, $2, $3, $4, $5)");
        command.Parameters.AddWithValue(mark.Channel);
        command.Parameters.AddWithValue(mark.PostUri);
        command.Parameters.AddWithValue(mark.Mark);
        command.Parameters.AddWithValue(mark.By);
        command.Parameters.AddWithValue(mark.At.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> MarksAsync(string channel, IReadOnlyCollection<string> postUris, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (postUris.Count == 0)
        {
            return found;
        }
        await using var command = database.CreateCommand(
            """
            select post_uri, mark from (
                select distinct on (post_uri) post_uri, mark from channel_marks
                where channel = $1 and post_uri = any($2) order by post_uri, id desc) latest
            where mark <> 'none'
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(postUris.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found[reader.GetString(0)] = reader.GetString(1);
        }
        return found;
    }

    public async Task<IReadOnlyList<Example>> ExamplesAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select latest.channel, latest.post_uri, latest.mark = 'more', s.vector, latest.at from (
                select distinct on (channel, post_uri) channel, post_uri, mark, at from channel_marks
                order by channel, post_uri, id desc) latest
            join scored_posts s on s.post_uri = latest.post_uri
            where latest.mark <> 'none'
            order by latest.channel, latest.post_uri
            """);
        var found = new List<Example>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new Example(
                reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetFieldValue<float[]>(3),
                new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero)));
        }
        return found;
    }

    public async Task<IReadOnlyList<(string PostUri, float[] Vector)>> KeptAfterAsync(string channel, string? afterUri, int limit, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select c.post_uri, s.vector from channel_posts c join scored_posts s on s.post_uri = c.post_uri
            where c.channel = $1 and c.post_uri > $2 order by c.post_uri limit $3
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(afterUri ?? "");
        command.Parameters.AddWithValue(limit);
        var found = new List<(string, float[])>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add((reader.GetString(0), reader.GetFieldValue<float[]>(1)));
        }
        return found;
    }

    public async Task RescoreAsync(string channel, IReadOnlyCollection<(string PostUri, float Score, float Closeness)> scores, CancellationToken cancellationToken)
    {
        if (scores.Count == 0)
        {
            return;
        }
        await using var command = database.CreateCommand(
            """
            update channel_posts c set score = u.score, closeness = u.closeness
            from unnest($2::text[], $3::real[], $4::real[]) as u(post_uri, score, closeness)
            where c.channel = $1 and c.post_uri = u.post_uri
            """);
        command.Parameters.AddWithValue(channel);
        command.Parameters.AddWithValue(scores.Select(s => s.PostUri).ToArray());
        command.Parameters.AddWithValue(scores.Select(s => s.Score).ToArray());
        command.Parameters.AddWithValue(scores.Select(s => s.Closeness).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task TrimAsync(long olderThanUs, CancellationToken cancellationToken)
    {
        await using var batch = database.CreateBatch();
        var held = new NpgsqlBatchCommand($"delete from channel_posts c where c.at_us < $1 and coalesce({LatestMark}, 'none') = 'none'");
        held.Parameters.AddWithValue(olderThanUs);
        batch.BatchCommands.Add(held);
        batch.BatchCommands.Add(new NpgsqlBatchCommand(
            "delete from scored_posts s where not exists (select 1 from channel_posts c where c.post_uri = s.post_uri)"));
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }
}
