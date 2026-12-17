using Microsoft.Extensions.Options;

namespace Social.Listening;

/// <summary>
/// What we have counted of one account, from the stream alone. Every number
/// fades: it halves each <see cref="GateOptions.HalfLifeDays"/>, so it says
/// what the account has been doing lately, and an account that goes quiet
/// drifts back to nothing. The numbers are as of <paramref name="AtUs"/>.
/// </summary>
/// <param name="Posts">Posts made.</param>
/// <param name="Originals">Of those, the ones that weren't replies to someone else.</param>
/// <param name="Linked">Of the posts, the ones that carried a link.</param>
/// <param name="Site">The site most of its links go to, as far as the count below can tell.</param>
/// <param name="SiteVotes">Links to <paramref name="Site"/>, less links to anywhere else. See <see cref="OneSite"/>.</param>
/// <param name="Responses">Replies, quotes and reposts its posts drew from other accounts.</param>
public readonly record struct Tally(
    float Posts, float Originals, float Linked, string? Site, float SiteVotes, float Responses, long AtUs)
{
    /// <summary>
    /// The share of the account's links that go to its main site. A link to the
    /// main site is a vote for it and a link elsewhere a vote against, and when
    /// the votes run out the next site takes its place. Where one site has most
    /// of the links, that leaves it holding (its links - the others), which
    /// gives its share back; where none has, the answer stays near a half.
    /// </summary>
    public double OneSite => Linked > 0 && Site is not null ? Math.Clamp((SiteVotes / Linked + 1) / 2, 0, 1) : 0;
}

/// <summary>How the service decides whose posts to score.</summary>
public sealed class GateOptions
{
    /// <summary>How long a count takes to fade to half.</summary>
    public double HalfLifeDays { get; set; } = 14;

    /// <summary>An account is judged as a publisher once its faded count of posts reaches this.</summary>
    public double PublisherPosts { get; set; } = 10;

    /// <summary>A publisher's posts are mostly its own: at least this share aren't replies to others.</summary>
    public double PublisherOriginals { get; set; } = 0.7;

    /// <summary>A publisher's posts mostly carry a link: at least this share.</summary>
    public double PublisherLinks { get; set; } = 0.5;

    /// <summary>A publisher's links mostly go to one site: at least this share.</summary>
    public double PublisherOneSite { get; set; } = 0.7;

    /// <summary>An account draws attention when other accounts reply to, quote and repost it this often a day.</summary>
    public double AttentionADay { get; set; } = 25;

    /// <summary>Of the posts by accounts not in the gate, one in this many is scored anyway. 0 for none.</summary>
    public int DrawOneIn { get; set; } = 50;

    /// <summary>A post with fewer characters to read than this isn't scored.</summary>
    public int MinWords { get; set; } = 25;

    /// <summary>An account is forgotten once it has been quiet this long and what is left of its counts is under <see cref="ForgetBelow"/>.</summary>
    public double ForgetAfterDays { get; set; } = 2;

    public double ForgetBelow { get; set; } = 2;
}

/// <summary>Why a post is scored.</summary>
public static class GateReasons
{
    /// <summary>Its author posts like a publisher: mostly its own posts, mostly with links, mostly to one site.</summary>
    public const string Publisher = "publisher";

    /// <summary>Its author's posts draw replies, quotes and reposts from many others.</summary>
    public const string Attention = "attention";

    /// <summary>It was drawn at random from the posts of everyone else.</summary>
    public const string Draw = "draw";
}

/// <summary>An account's counts, and those that left the table, since the last time the changes were taken.</summary>
public sealed record TallyChanges(IReadOnlyList<(string Did, Tally Tally)> Changed, IReadOnlyList<string> Forgotten);

/// <summary>
/// The running counts for every account the stream has shown us lately, held
/// in memory and saved in batches. Whether an account's posts are scored is
/// worked out from its counts each time it posts, so there is no list of
/// accounts to keep: an account is in while its counts say so.
/// </summary>
public sealed class Tallies(IOptions<ListeningOptions> options)
{
    private const double UsADay = 86_400_000_000d;
    private static readonly double Ln2 = Math.Log(2);

    private readonly Lock gate = new();
    // Most accounts are did:plc, whose 24 characters are 120 bits: kept as a number, an account costs a third of what its text would.
    private readonly Dictionary<UInt128, Tally> plc = [];
    private readonly Dictionary<string, Tally> others = new(StringComparer.Ordinal);
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    private readonly List<string> forgotten = [];
    private readonly Dictionary<string, string> sites = new(StringComparer.Ordinal);

    private GateOptions Gate => options.Value.Gate;

    /// <summary>The time of the first event counted, in Jetstream's microseconds. 0 before there is one.</summary>
    public long SinceUs { get; private set; }

    /// <summary>The time of the last event counted. An event at or before it has been counted already.</summary>
    public long ThroughUs { get; private set; }

    public int Count
    {
        get
        {
            lock (gate)
            {
                return plc.Count + others.Count;
            }
        }
    }

    /// <summary>Starts from what was saved.</summary>
    public void Load(IEnumerable<(string Did, Tally Tally)> saved, long sinceUs, long throughUs)
    {
        lock (gate)
        {
            plc.Clear();
            others.Clear();
            changed.Clear();
            forgotten.Clear();
            foreach (var (did, tally) in saved)
            {
                Set(did, tally with { Site = Shared(tally.Site) });
            }
            (SinceUs, ThroughUs) = (sinceUs, throughUs);
        }
    }

    /// <summary>Counts a post, and returns its author's counts with it in them.</summary>
    public Tally Posted(string did, long atUs, bool original, string? site)
    {
        lock (gate)
        {
            var now = Faded(Find(did), atUs);
            var (main, votes) = (now.Site, now.SiteVotes);
            if (site is not null)
            {
                if (main == site)
                {
                    votes++;
                }
                else if (votes >= 1)
                {
                    votes--;
                }
                else
                {
                    (main, votes) = (Shared(site), 1);
                }
            }
            now = now with
            {
                Posts = now.Posts + 1, Originals = now.Originals + (original ? 1 : 0), Linked = now.Linked + (site is null ? 0 : 1),
                Site = main, SiteVotes = votes,
            };
            Keep(did, now, atUs);
            return now;
        }
    }

    /// <summary>Counts a reply to, quote of or repost of an account's post by another account.</summary>
    public void Responded(string toDid, long atUs)
    {
        lock (gate)
        {
            var now = Faded(Find(toDid), atUs);
            Keep(toDid, now with { Responses = now.Responses + 1 }, atUs);
        }
    }

    /// <summary>An account's counts as they stand at <paramref name="atUs"/>, or null when we hold none.</summary>
    public Tally? Of(string did, long atUs)
    {
        lock (gate)
        {
            return Find(did) is { AtUs: > 0 } found ? Faded(found, atUs) : null;
        }
    }

    /// <summary>
    /// Why an account's posts are scored, going by its counts, or null when they aren't.
    /// </summary>
    public string? Why(Tally tally)
    {
        var o = Gate;
        if (tally.Posts >= o.PublisherPosts && tally.Originals >= o.PublisherOriginals * tally.Posts
            && tally.Linked >= o.PublisherLinks * tally.Posts && tally.OneSite >= o.PublisherOneSite)
        {
            return GateReasons.Publisher;
        }
        return ResponsesADay(tally) >= o.AttentionADay ? GateReasons.Attention : null;
    }

    /// <summary>
    /// How many responses a day an account's faded count stands for. A steady
    /// rate held for ever adds up to the rate times a fixed number of days, and
    /// for a shorter time to fewer, so the count is divided by the days the
    /// counting has run, weighted as the counts are. In its first day the
    /// counting is taken to have run a day.
    /// </summary>
    public double ResponsesADay(Tally tally)
    {
        var halfLife = Gate.HalfLifeDays;
        var ran = SinceUs > 0 ? Math.Max(0, tally.AtUs - SinceUs) / UsADay : 0;
        var days = halfLife / Ln2 * (1 - Math.Pow(0.5, ran / halfLife));
        return tally.Responses / Math.Max(1, days);
    }

    /// <summary>
    /// Whether a post by an account outside the gate is one of the few scored
    /// anyway. It goes by the post's address, so the same post is always
    /// answered the same way.
    /// </summary>
    public bool Drawn(string postUri)
    {
        if (Gate.DrawOneIn <= 0)
        {
            return false;
        }
        var hash = 2166136261u;
        foreach (var c in postUri)
        {
            hash = (hash ^ c) * 16777619u;
        }
        return hash % (uint)Gate.DrawOneIn == 0;
    }

    /// <summary>
    /// Forgets the accounts that have gone quiet with little to their name, and
    /// hands over what has changed since the last call, to be saved.
    /// </summary>
    public TallyChanges TakeChanges(long nowUs)
    {
        lock (gate)
        {
            var idle = (long)(Gate.ForgetAfterDays * UsADay);
            foreach (var key in plc.Where(e => Forgettable(e.Value, nowUs, idle)).Select(e => e.Key).ToList())
            {
                plc.Remove(key);
                Forget(AccountKey.Did(key));
            }
            foreach (var did in others.Where(e => Forgettable(e.Value, nowUs, idle)).Select(e => e.Key).ToList())
            {
                others.Remove(did);
                Forget(did);
            }
            var taken = new TallyChanges([.. changed.Select(did => (did, Find(did)))], [.. forgotten]);
            changed.Clear();
            forgotten.Clear();
            return taken;
        }
    }

    /// <summary>Puts back changes that couldn't be saved, so the next save carries them.</summary>
    public void PutBack(TallyChanges changes)
    {
        lock (gate)
        {
            foreach (var (did, _) in changes.Changed)
            {
                if (Find(did).AtUs > 0)
                {
                    changed.Add(did);
                }
            }
            forgotten.AddRange(changes.Forgotten.Where(did => Find(did).AtUs == 0));
        }
    }

    private bool Forgettable(Tally tally, long nowUs, long idle)
    {
        if (nowUs - tally.AtUs < idle)
        {
            return false;
        }
        var faded = Faded(tally, nowUs);
        return faded.Posts < Gate.ForgetBelow && faded.Responses < Gate.ForgetBelow;
    }

    private void Forget(string did)
    {
        changed.Remove(did);
        forgotten.Add(did);
    }

    private Tally Faded(Tally tally, long atUs)
    {
        if (tally.AtUs == 0 || atUs <= tally.AtUs)
        {
            return tally.AtUs == 0 ? tally with { AtUs = atUs } : tally;
        }
        var by = (float)Math.Pow(0.5, (atUs - tally.AtUs) / (Gate.HalfLifeDays * UsADay));
        return new Tally(tally.Posts * by, tally.Originals * by, tally.Linked * by, tally.Site, tally.SiteVotes * by, tally.Responses * by, atUs);
    }

    private void Keep(string did, Tally tally, long atUs)
    {
        Set(did, tally);
        changed.Add(did);
        if (SinceUs == 0)
        {
            SinceUs = atUs;
        }
        if (atUs > ThroughUs)
        {
            ThroughUs = atUs;
        }
    }

    private Tally Find(string did) =>
        AccountKey.TryPlc(did, out var key) ? plc.GetValueOrDefault(key) : others.GetValueOrDefault(did);

    private void Set(string did, Tally tally)
    {
        if (AccountKey.TryPlc(did, out var key))
        {
            plc[key] = tally;
        }
        else
        {
            others[did] = tally;
        }
    }

    /// <summary>One copy of each site's name, however many accounts link to it.</summary>
    private string? Shared(string? site)
    {
        if (site is null)
        {
            return null;
        }
        if (!sites.TryGetValue(site, out var one))
        {
            sites[site] = one = site;
        }
        return one;
    }
}

/// <summary>A did:plc account's identifier as a number: its 24 characters are base 32, five bits each.</summary>
public static class AccountKey
{
    private const string Prefix = "did:plc:";
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public static bool TryPlc(string did, out UInt128 key)
    {
        key = 0;
        if (did.Length != Prefix.Length + 24 || !did.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        foreach (var c in did.AsSpan(Prefix.Length))
        {
            var value = c is >= 'a' and <= 'z' ? c - 'a' : c is >= '2' and <= '7' ? c - '2' + 26 : -1;
            if (value < 0)
            {
                return false;
            }
            key = (key << 5) | (UInt128)value;
        }
        return true;
    }

    public static string Did(UInt128 key) => string.Create(Prefix.Length + 24, key, static (span, key) =>
    {
        Prefix.CopyTo(span);
        for (var i = 23; i >= 0; i--)
        {
            span[Prefix.Length + i] = Alphabet[(int)(key & 31)];
            key >>= 5;
        }
    });
}
