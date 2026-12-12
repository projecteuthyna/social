using Npgsql;
using Social.Storage;

namespace Social.Listening;

/// <summary>An account on the follow list.</summary>
public sealed record Followed(string Did, string Handle, string? Name, DateTimeOffset AddedAt);

/// <summary>
/// A post on the feed: a pointer, with no text. <paramref name="ActorDid"/> is
/// the account on the follow list that put it there, by posting it or by
/// reposting it; for a repost, <paramref name="RepostUri"/> is the repost's own address.
/// </summary>
public sealed record FeedEntry(long Id, string PostUri, string PostDid, string ActorDid, string? RepostUri, long AtUs);

/// <summary>
/// What a viewer of the feed told Bluesky's app about a post: that they want
/// more like it, or less. One is kept for a viewer and a post, the latest.
/// </summary>
public sealed record FeedSignal(string ViewerDid, string PostUri, bool More, DateTimeOffset At);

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

    /// <summary>Takes accounts off, with what they put on the feed. Returns the ones that were there.</summary>
    Task<IReadOnlyList<string>> UnfollowAsync(IReadOnlyCollection<string> dids, CancellationToken cancellationToken);

    /// <summary>Adds a post to the feed. A post already on it stays where it is; false then.</summary>
    Task<bool> AddAsync(FeedEntry entry, CancellationToken cancellationToken);

    Task RemovePostAsync(string postUri, CancellationToken cancellationToken);

    Task RemoveRepostAsync(string repostUri, CancellationToken cancellationToken);

    /// <summary>Entries newest first, starting after the one at (<paramref name="beforeUs"/>, <paramref name="beforeId"/>) when given.</summary>
    Task<IReadOnlyList<FeedEntry>> PageAsync(int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken);

    /// <summary>Drops entries older than <paramref name="olderThanUs"/>.</summary>
    Task TrimAsync(long olderThanUs, CancellationToken cancellationToken);

    Task<long> CountAsync(CancellationToken cancellationToken);

    /// <summary>The authors of the posts on the feed, which is who a deleted post on it can belong to.</summary>
    Task<IReadOnlyCollection<string>> PostAuthorsAsync(CancellationToken cancellationToken);

    /// <summary>Keeps signals. A viewer's later signal on a post replaces their earlier one.</summary>
    Task SignalAsync(IReadOnlyCollection<FeedSignal> signals, CancellationToken cancellationToken);

    /// <summary>How many signals are kept, of each kind.</summary>
    Task<(long More, long Less)> SignalCountsAsync(CancellationToken cancellationToken);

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
    private readonly Dictionary<(string Viewer, string Post), FeedSignal> signals = [];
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

    public Task<IReadOnlyList<FeedEntry>> PageAsync(int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<FeedEntry>>([.. entries
                .Where(e => beforeUs is not { } us || e.AtUs < us || (e.AtUs == us && e.Id < (beforeId ?? long.MaxValue)))
                .OrderByDescending(e => e.AtUs).ThenByDescending(e => e.Id).Take(limit)]);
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
            foreach (var signal in given)
            {
                signals[(signal.ViewerDid, signal.PostUri)] = signal;
            }
        }
        return Task.CompletedTask;
    }

    public Task<(long More, long Less)> SignalCountsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(((long)signals.Values.Count(s => s.More), (long)signals.Values.Count(s => !s.More)));
        }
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
        await using var command = database.CreateCommand("select did, handle, name, added_at from follow_list order by lower(handle)");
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
            insert into follow_list (did, handle, name, added_at)
            select * from unnest($1::text[], $2::text[], $3::text[], $4::timestamptz[])
            on conflict (did) do nothing
            returning did, handle, name, added_at
            """);
        command.Parameters.AddWithValue(accounts.Select(a => a.Did).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.Handle).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.Name).ToArray());
        command.Parameters.AddWithValue(accounts.Select(a => a.AddedAt.UtcDateTime).ToArray());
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
                new DateTimeOffset(reader.GetDateTime(3), TimeSpan.Zero)));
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

    public async Task<IReadOnlyList<FeedEntry>> PageAsync(int limit, long? beforeUs, long? beforeId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select id, post_uri, post_did, actor_did, repost_uri, at_us from feed_entries
            where $1::bigint is null or (at_us, id) < ($1, $2)
            order by at_us desc, id desc limit $3
            """);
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

    public async Task SignalAsync(IReadOnlyCollection<FeedSignal> signals, CancellationToken cancellationToken)
    {
        // One statement can't change a row twice, so only the last signal for a viewer and a post is sent.
        var last = signals.GroupBy(s => (s.ViewerDid, s.PostUri)).Select(g => g.Last()).ToList();
        if (last.Count == 0)
        {
            return;
        }
        await using var command = database.CreateCommand(
            """
            insert into feed_signals (viewer_did, post_uri, more, at)
            select * from unnest($1::text[], $2::text[], $3::boolean[], $4::timestamptz[])
            on conflict (viewer_did, post_uri) do update set more = excluded.more, at = excluded.at
            """);
        command.Parameters.AddWithValue(last.Select(s => s.ViewerDid).ToArray());
        command.Parameters.AddWithValue(last.Select(s => s.PostUri).ToArray());
        command.Parameters.AddWithValue(last.Select(s => s.More).ToArray());
        command.Parameters.AddWithValue(last.Select(s => s.At.UtcDateTime).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<(long More, long Less)> SignalCountsAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "select count(*) filter (where more), count(*) filter (where not more) from feed_signals");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1));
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
