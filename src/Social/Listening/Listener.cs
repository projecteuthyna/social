using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace Social.Listening;

/// <summary>What the reader is doing, for <c>feed_status</c>. Counts are since the service started.</summary>
public sealed class ListeningStatus
{
    private long posts, files, fileBytes, lastEventUs, lastFileUs;

    public volatile bool Connected;
    public volatile string? Host;
    public volatile string? LastFile;
    public volatile string? Trouble;

    public long Posts => Interlocked.Read(ref posts);
    public long Files => Interlocked.Read(ref files);
    public long FileBytes => Interlocked.Read(ref fileBytes);
    public long LastEventUs => Interlocked.Read(ref lastEventUs);
    public long LastFileUs => Interlocked.Read(ref lastFileUs);

    public void Saw(long timeUs, bool post)
    {
        Interlocked.Exchange(ref lastEventUs, timeUs);
        if (post)
        {
            Interlocked.Increment(ref posts);
        }
    }

    public void Wrote(ArchiveFile file)
    {
        Interlocked.Increment(ref files);
        Interlocked.Add(ref fileBytes, file.Gzip.Length);
        Interlocked.Exchange(ref lastFileUs, file.ThroughUs);
        LastFile = file.Name;
    }
}

/// <summary>
/// Decides what each event from the stream means for us. A post tagged
/// English, or with no language tag, goes to the archive, and a post tagged
/// only with other languages doesn't. A post goes on the feed, whatever its
/// language, when its author is on the follow list
/// and it isn't a reply, or is a reply to the author's own post or to another
/// account on the list. A repost by an account on the list puts the reposted
/// post on the feed. Deleting a post, or undoing a repost, takes it off.
/// </summary>
public sealed class Listener(IListeningStore store, ArchiveWriter archive, ListeningStatus status)
{
    private FrozenSet<string> follows = FrozenSet<string>.Empty;

    // Whose posts are on the feed: a deletion by anyone else can't concern it.
    private readonly ConcurrentDictionary<string, byte> authors = new(StringComparer.Ordinal);

    /// <summary>Posts at or before this time are in the archive already: after a restart the stream repeats them.</summary>
    public long ArchivedThroughUs { get; set; }

    /// <summary>Reads the follow list again, and on the first call whose posts are on the feed.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken, bool first = false)
    {
        var list = await store.FollowsAsync(cancellationToken);
        follows = list.Select(f => f.Did).ToFrozenSet(StringComparer.Ordinal);
        if (first)
        {
            foreach (var did in await store.PostAuthorsAsync(cancellationToken))
            {
                authors.TryAdd(did, 0);
            }
        }
    }

    /// <summary>Takes one message from the stream.</summary>
    public async ValueTask HandleAsync(ReadOnlyMemory<byte> json, CancellationToken cancellationToken)
    {
        if (!StreamEvent.TryRead(json, out var read))
        {
            return;
        }
        var newPost = read is { Collection: StreamEvent.Post, Operation: StreamEvent.Create };
        status.Saw(read.TimeUs, newPost);
        if (newPost && read.ForArchive && read.TimeUs > ArchivedThroughUs)
        {
            archive.Add(json.Span, read.TimeUs);
        }

        switch (read)
        {
            case { Collection: StreamEvent.Post, Operation: StreamEvent.Create } when follows.Contains(read.Did):
                if (read.ReplyParent is null || StreamEvent.DidOf(read.ReplyParent) is { } parent && (parent == read.Did || follows.Contains(parent)))
                {
                    authors.TryAdd(read.Did, 0);
                    await store.AddAsync(new FeedEntry(0, read.Uri, read.Did, read.Did, null, read.TimeUs), cancellationToken);
                }
                break;
            case { Collection: StreamEvent.Repost, Operation: StreamEvent.Create } when follows.Contains(read.Did):
                var author = StreamEvent.DidOf(read.Subject)!;
                authors.TryAdd(author, 0);
                await store.AddAsync(new FeedEntry(0, read.Subject!, author, read.Did, read.Uri, read.TimeUs), cancellationToken);
                break;
            case { Collection: StreamEvent.Post, Operation: StreamEvent.Delete } when authors.ContainsKey(read.Did):
                await store.RemovePostAsync(read.Uri, cancellationToken);
                break;
            case { Collection: StreamEvent.Repost, Operation: StreamEvent.Delete } when follows.Contains(read.Did):
                await store.RemoveRepostAsync(read.Uri, cancellationToken);
                break;
        }
    }
}
