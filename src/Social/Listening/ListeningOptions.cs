namespace Social.Listening;

/// <summary>How the service listens to Bluesky: the stream it reads, the archive it keeps, and the feed it serves.</summary>
public sealed class ListeningOptions
{
    /// <summary>Off, nothing connects to Bluesky's stream: for tests and a laptop.</summary>
    public bool Enabled { get; set; }

    /// <summary>Bluesky's Jetstream hosts. The first is used; the others are fallen back to when it fails.</summary>
    public string[] JetstreamHosts { get; set; } =
    [
        "jetstream2.us-west.bsky.network", "jetstream1.us-west.bsky.network",
        "jetstream2.us-east.bsky.network", "jetstream1.us-east.bsky.network",
    ];

    /// <summary>A stream that has sent nothing for this long is taken to be dead, and reconnected.</summary>
    public TimeSpan Silence { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A cursor is a host's own clock, so on a change of host the reader
    /// starts this much earlier and takes some posts twice instead of missing any.
    /// </summary>
    public TimeSpan HostChangeRewind { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The blob container the archive is written to. Left unset, the archive is discarded.</summary>
    public Uri? ArchiveContainer { get; set; }

    public string ArchivePrefix { get; set; } = "posts";

    /// <summary>A file is closed and written once it is this old.</summary>
    public TimeSpan ArchiveEvery { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A file is closed once it holds this many bytes of posts, before compression.</summary>
    public long ArchiveFileBytes { get; set; } = 32 * 1024 * 1024;

    /// <summary>How long a post stays on the feed.</summary>
    public TimeSpan FeedWindow { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The feed's record key on our Bluesky account, the last part of its address.</summary>
    public string FeedKey { get; set; } = "euthyna";

    /// <summary>
    /// The Bluesky accounts the feed answers, as handles or DIDs separated by
    /// commas. Everyone else gets an empty feed.
    /// </summary>
    public string FeedViewers { get; set; } = "";

    /// <summary>Where a did:plc account's signing key is looked up.</summary>
    public Uri PlcDirectory { get; set; } = new("https://plc.directory/");

    /// <summary>How often the follow list is read again from the database.</summary>
    public TimeSpan FollowsRefresh { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The record key of Euthyna Not, the feed of the posts the scoring would leave out.</summary>
    public string NotFeedKey { get; set; } = "euthyna-not";

    /// <summary>
    /// On, the feed leaves out the posts scored under the line, the ones Euthyna Not shows. Off, every post is on
    /// the feed whatever its score.
    /// </summary>
    public bool Filtering { get; set; } = true;

    /// <summary>The folder the embedding model's files are in: under the service's own folder unless a full path.</summary>
    public string ModelFolder { get; set; } = "model";

    /// <summary>How often the service looks for posts on the feed that have no score yet.</summary>
    public TimeSpan ScoreEvery { get; set; } = TimeSpan.FromSeconds(5);
}
