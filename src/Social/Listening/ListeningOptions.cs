namespace Social.Listening;

/// <summary>How the service listens to Bluesky: the stream it reads, the archive it keeps, and whose posts it scores.</summary>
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

    /// <summary>Whose posts are scored.</summary>
    public GateOptions Gate { get; set; } = new();

    /// <summary>How long a post stays in a channel. A marked post is kept for as long as its mark.</summary>
    public TimeSpan ChannelWindow { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// A post that misses a channel by no more than this is kept beside it, so a person can see what the channel
    /// just leaves out and mark what it should have taken.
    /// </summary>
    public float Margin { get; set; } = 0.05f;

    /// <summary>How many posts can wait to be scored. Past that, new ones are passed over and counted.</summary>
    public int ScoringQueue { get; set; } = 5000;

    /// <summary>The folder the embedding model's files are in: under the service's own folder unless a full path.</summary>
    public string ModelFolder { get; set; } = "model";

    /// <summary>
    /// Feeds to take down from our Bluesky account when the service starts: the record keys of feeds the service
    /// once published and no longer serves.
    /// </summary>
    public string[] RetiredFeeds { get; set; } = [];
}
