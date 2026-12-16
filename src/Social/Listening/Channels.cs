using Social.Posting.Platforms;
using System.Numerics.Tensors;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Posting;

namespace Social.Listening;

/// <summary>One sentence of a channel's definition, with its vector.</summary>
public sealed record ChannelLine(string Text, float[] Vector);

/// <summary>
/// A channel: the discourse on one topic. It is defined in plain words, by
/// sentences describing what belongs in it and sentences describing what
/// doesn't, and by the posts people have marked. A post is in the channel when
/// its score is at or over <paramref name="Line"/> and its closeness is at or
/// over <paramref name="MinCloseness"/>.
/// </summary>
/// <param name="Key">The channel's name in addresses: lower-case letters, digits and hyphens.</param>
/// <param name="Model">The embedding model the sentences' vectors came from.</param>
public sealed record Channel(
    string Key, string Name, IReadOnlyList<ChannelLine> Belongs, IReadOnlyList<ChannelLine> DoesNotBelong, float Line, float MinCloseness,
    string Model)
{
    public const float DefaultLine = 0;

    /// <summary>
    /// How close a post has to be to what belongs before its score counts. Most
    /// of what is scored has nothing to do with a channel, and is no closer to
    /// what belongs than to what doesn't: its score is near zero whichever way,
    /// and only its distance from both says so. With sentences alone as the
    /// examples, the posts that are plainly about a channel's topic come out
    /// from about 0.3 up.
    /// </summary>
    public const float DefaultMinCloseness = 0.3f;

    /// <summary>
    /// The channel the service starts with: the discourse on what Congress's
    /// agenda is and should be. Each sentence says what a thing is and never
    /// what it isn't: to the model, "nothing to do with Congress" is a sentence
    /// about Congress.
    /// </summary>
    public static readonly (string Key, string Name, string[] Belongs, string[] DoesNotBelong) Agenda =
    (
        "legislative-agenda", "Legislative agenda",
        [
            "What Congress should do in its new session: the priorities lawmakers ought to take up first.",
            "The legislative agenda of the new Congress: the bills and issues its leaders plan to bring to the floor.",
            "Calls on Congress to act on an issue or pass a law, from advocates, commentators and voters.",
            "Party leaders, committee chairs and caucuses setting out their priorities and plans for the session.",
            "Arguments over what Congress should leave alone, drop or block in the coming session.",
            "What the House and Senate are expected to take up this week, this month or this year.",
        ],
        [
            "News of what happened: a vote's result, a hearing held, a bill passed or signed.",
            "The president, the White House and federal agencies: executive orders, appointments and statements.",
            "Court rulings, trials, indictments and legal cases.",
            "Election campaigns: candidates, polls, endorsements and fundraising.",
            "State and local government, and the politics of other countries.",
            "A politician's remark, a gaffe, a feud or a scandal.",
        ]
    );

    public Bar Bar(float margin) => new(Line, MinCloseness, margin);
}

/// <summary>
/// What the scoring says of one post for one channel, and the examples that say it.
/// </summary>
/// <param name="Score">How much more the post is like what belongs than like what doesn't.</param>
/// <param name="Closeness">How like what belongs the post is, whatever else it is like.</param>
public sealed record Verdict(float Score, float Closeness, IReadOnlyList<Near> Belongs, IReadOnlyList<Near> DoesNotBelong);

/// <summary>An example a post was close to: a post someone marked, or a sentence of the channel.</summary>
public sealed record Near(string? PostUri, string? Sentence, float Similarity);

/// <summary>
/// How often the scoring agrees with the marks, each post scored without
/// counting its own mark.
/// </summary>
public sealed record Agreement(int MarkedLess, int LessLeftOut, int MarkedMore, int MoreKept);

/// <summary>A post waiting to be scored. Its words are held only until it is.</summary>
public sealed record ToScore(string PostUri, string AuthorDid, long AtUs, string Why, string Words);

/// <summary>What the scoring has done since the service started.</summary>
public sealed record ScoringCounts(long Scored, long Kept, long PassedOver, int Waiting);

/// <summary>
/// Scores posts for the channels. A post's words become a vector, once; for
/// each channel its score is how close that vector is to the nearest examples
/// of what belongs, less how close it is to the nearest examples of what
/// doesn't. The examples are the channel's sentences and the posts people
/// marked, so a mark counts from the next post on.
/// </summary>
public sealed class Scorer(IListeningStore store, IEmbedder embedder, IOptions<ListeningOptions> options)
{
    /// <summary>How many of the nearest examples on each side a score is taken from.</summary>
    public const int Nearest = 3;
    private const int RescoreBatch = 500;

    private readonly Lock gate = new();
    private readonly System.Threading.Channels.Channel<ToScore> waiting =
        System.Threading.Channels.Channel.CreateUnbounded<ToScore>(new() { SingleReader = true });
    private IReadOnlyDictionary<string, Channel> channels = new Dictionary<string, Channel>();
    private IReadOnlyList<Example> examples = [];
    // The channels whose kept posts are to be scored again, and how far that has got.
    private readonly Dictionary<string, string?> rescoring = new(StringComparer.Ordinal);
    private long scored, kept, passedOver;
    private int pending;

    public bool Ready => embedder.Ready;

    public float Margin => options.Value.Margin;

    /// <summary>The channels as last read, by key. Empty until the first <see cref="RefreshAsync"/>, or with no model.</summary>
    public IReadOnlyDictionary<string, Channel> Channels => channels;

    public IReadOnlyList<Example> Examples => examples;

    public ScoringCounts Counts => new(
        Interlocked.Read(ref scored), Interlocked.Read(ref kept), Interlocked.Read(ref passedOver), Volatile.Read(ref pending));

    /// <summary>Whether a channel's kept posts are still being scored again after it changed.</summary>
    public bool Rescoring(string channel)
    {
        lock (gate)
        {
            return rescoring.ContainsKey(channel);
        }
    }

    /// <summary>Reads the channels and the examples again. The first time, with no channel kept, it makes the first one.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!embedder.Ready)
        {
            return;
        }
        var docs = await store.ChannelsAsync(cancellationToken);
        if (docs.Count == 0)
        {
            var (key, name, belongs, doesNotBelong) = Channel.Agenda;
            await store.SaveChannelAsync(Write(Embedded(key, name, belongs, doesNotBelong, Channel.DefaultLine, Channel.DefaultMinCloseness)), cancellationToken);
            docs = await store.ChannelsAsync(cancellationToken);
        }
        var read = new Dictionary<string, Channel>(StringComparer.Ordinal);
        foreach (var doc in docs)
        {
            if (Read(doc) is not { } channel)
            {
                continue;
            }
            // Set with another model: the words stand, and are read again.
            read[channel.Key] = channel.Model == embedder.Model
                ? channel
                : Embedded(channel.Key, channel.Name, [.. channel.Belongs.Select(l => l.Text)], [.. channel.DoesNotBelong.Select(l => l.Text)], channel.Line, channel.MinCloseness);
        }
        var found = await store.ExamplesAsync(cancellationToken);
        lock (gate)
        {
            (channels, examples) = (read, found);
        }
    }

    /// <summary>
    /// Asks for a post to be scored. False when it wasn't taken: there is no
    /// model, or too many are waiting already.
    /// </summary>
    public bool Ask(ToScore post)
    {
        if (!embedder.Ready)
        {
            return false;
        }
        if (Volatile.Read(ref pending) >= options.Value.ScoringQueue)
        {
            Interlocked.Increment(ref passedOver);
            return false;
        }
        Interlocked.Increment(ref pending);
        waiting.Writer.TryWrite(post);
        return true;
    }

    /// <summary>Waits until every post asked for has been scored and kept, or the time runs out.</summary>
    public async Task DrainAsync(TimeSpan limit, TimeProvider time, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + limit;
        while (Volatile.Read(ref pending) > 0 && time.GetUtcNow() < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken);
        }
    }

    /// <summary>
    /// Scores the posts that are waiting, up to <paramref name="most"/>, and
    /// keeps the ones that came within reach of a channel. Waits up to
    /// <paramref name="wait"/> for the first. Returns how many it took.
    /// </summary>
    public async Task<int> ScoreWaitingAsync(int most, TimeSpan wait, CancellationToken cancellationToken)
    {
        var taken = new List<ToScore>();
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            first.CancelAfter(wait);
            try
            {
                if (await waiting.Reader.WaitToReadAsync(first.Token))
                {
                    while (taken.Count < most && waiting.Reader.TryRead(out var post))
                    {
                        taken.Add(post);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
        }
        try
        {
            var keep = new List<ScoredPost>();
            foreach (var post in taken)
            {
                if (Embed(post.Words) is not { } vector)
                {
                    continue;
                }
                Interlocked.Increment(ref scored);
                var near = Reached(vector, post.PostUri);
                if (near.Count > 0)
                {
                    keep.Add(new ScoredPost(post.PostUri, post.AuthorDid, post.AtUs, post.Why, embedder.Model, vector, near));
                }
            }
            await store.KeepAsync(keep, cancellationToken);
            Interlocked.Add(ref kept, keep.Count);
        }
        catch
        {
            // Not kept: they wait again, so a database that is briefly away costs no post.
            foreach (var post in taken)
            {
                waiting.Writer.TryWrite(post);
            }
            throw;
        }
        Interlocked.Add(ref pending, -taken.Count);
        return taken.Count;
    }

    /// <summary>The channels a vector is in, or just outside, with what each made of it.</summary>
    private List<ChannelScore> Reached(float[] vector, string postUri)
    {
        var near = new List<ChannelScore>();
        foreach (var channel in channels.Values)
        {
            var verdict = Judge(channel, vector, postUri);
            var bar = channel.Bar(Margin);
            if (bar.In(verdict.Score, verdict.Closeness) || bar.JustOutside(verdict.Score, verdict.Closeness))
            {
                near.Add(new ChannelScore(channel.Key, verdict.Score, verdict.Closeness));
            }
        }
        return near;
    }

    private float[]? Embed(string text)
    {
        try
        {
            return embedder.Embed(text);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // One post the model can't read mustn't hold up the rest.
            return null;
        }
    }

    /// <summary>Scores a vector for a channel against its examples, leaving out the example for <paramref name="notCounting"/>.</summary>
    public Verdict Judge(Channel channel, float[] vector, string? notCounting = null)
    {
        var known = examples;
        var belongs = Closest(vector, channel.Belongs, known, channel.Key, true, notCounting);
        var doesNot = Closest(vector, channel.DoesNotBelong, known, channel.Key, false, notCounting);
        var closeness = Mean(belongs);
        return new Verdict(closeness - Mean(doesNot), closeness, belongs, doesNot);
    }

    private static float Mean(IReadOnlyList<Near> near) => near.Count == 0 ? 0 : near.Average(n => n.Similarity);

    private static List<Near> Closest(
        float[] vector, IReadOnlyList<ChannelLine> lines, IReadOnlyList<Example> known, string channel, bool more, string? notCounting)
    {
        var near = new List<Near>(lines.Count + 8);
        foreach (var line in lines)
        {
            if (line.Vector.Length == vector.Length)
            {
                near.Add(new Near(null, line.Text, TensorPrimitives.Dot(vector, line.Vector)));
            }
        }
        foreach (var example in known)
        {
            if (example.More == more && example.Channel == channel && example.PostUri != notCounting && example.Vector.Length == vector.Length)
            {
                near.Add(new Near(example.PostUri, null, TensorPrimitives.Dot(vector, example.Vector)));
            }
        }
        near.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
        return near.Count > Nearest ? near[..Nearest] : near;
    }

    /// <summary>
    /// Sets a channel's name and definition, making the channel if there is
    /// none by that key. Its kept posts are scored again, a batch at a time, by <see cref="RescoreSomeAsync"/>.
    /// </summary>
    public async Task<Channel> SetChannelAsync(
        string key, string name, IReadOnlyList<string> belongs, IReadOnlyList<string> doesNotBelong, float? line, float? minCloseness,
        CancellationToken cancellationToken)
    {
        if (!embedder.Ready)
        {
            throw new CheckProblem("This copy of the service has no embedding model, so it scores nothing and the channel wasn't changed.");
        }
        var was = channels.GetValueOrDefault(key);
        var set = Embedded(
            key, name, belongs, doesNotBelong, line ?? was?.Line ?? Channel.DefaultLine,
            minCloseness ?? was?.MinCloseness ?? Channel.DefaultMinCloseness);
        await store.SaveChannelAsync(Write(set), cancellationToken);
        await RefreshAsync(cancellationToken);
        RescoreFromStart(key);
        return set;
    }

    /// <summary>Has a channel's kept posts scored again: its examples have changed.</summary>
    public void RescoreFromStart(string channel)
    {
        lock (gate)
        {
            rescoring[channel] = null;
        }
    }

    /// <summary>Scores again a batch of the kept posts of one channel that changed. False when there is nothing left to do.</summary>
    public async Task<bool> RescoreSomeAsync(CancellationToken cancellationToken)
    {
        string key;
        string? through;
        lock (gate)
        {
            if (rescoring.Count == 0)
            {
                return false;
            }
            (key, through) = rescoring.First();
        }
        if (!channels.TryGetValue(key, out var channel))
        {
            lock (gate)
            {
                rescoring.Remove(key);
            }
            return true;
        }
        var batch = await store.KeptAfterAsync(key, through, RescoreBatch, cancellationToken);
        await store.RescoreAsync(key, [.. batch.Select(p =>
        {
            var verdict = Judge(channel, p.Vector, p.PostUri);
            return (p.PostUri, verdict.Score, verdict.Closeness);
        })], cancellationToken);
        lock (gate)
        {
            // Asked for again while this batch was scored: it starts over.
            if (rescoring.TryGetValue(key, out var now) && now == through)
            {
                if (batch.Count < RescoreBatch)
                {
                    rescoring.Remove(key);
                }
                else
                {
                    rescoring[key] = batch[^1].PostUri;
                }
            }
            return rescoring.Count > 0;
        }
    }

    /// <summary>How the scoring does on a channel's marked posts, each scored as if its own mark hadn't been made.</summary>
    public Agreement Agreement(Channel channel)
    {
        var bar = channel.Bar(Margin);
        int less = 0, leftOut = 0, more = 0, keptIn = 0;
        foreach (var example in examples)
        {
            if (example.Channel != channel.Key)
            {
                continue;
            }
            var verdict = Judge(channel, example.Vector, example.PostUri);
            var isIn = bar.In(verdict.Score, verdict.Closeness);
            if (example.More)
            {
                more++;
                keptIn += isIn ? 1 : 0;
            }
            else
            {
                less++;
                leftOut += isIn ? 0 : 1;
            }
        }
        return new Agreement(less, leftOut, more, keptIn);
    }

    private Channel Embedded(
        string key, string name, IReadOnlyList<string> belongs, IReadOnlyList<string> doesNotBelong, float line, float minCloseness) => new(
        key, name,
        [.. belongs.Select(t => new ChannelLine(t, embedder.Embed(t)))], [.. doesNotBelong.Select(t => new ChannelLine(t, embedder.Embed(t)))],
        line, minCloseness, embedder.Model);

    private static ChannelDoc Write(Channel channel) => new(channel.Key, channel.Name, new JsonObject
    {
        ["model"] = channel.Model,
        ["line"] = channel.Line,
        ["minCloseness"] = channel.MinCloseness,
        ["belongs"] = Lines(channel.Belongs),
        ["doesNotBelong"] = Lines(channel.DoesNotBelong),
    }.ToJsonString());

    private static JsonArray Lines(IReadOnlyList<ChannelLine> lines) => new(
        [.. lines.Select(l => (JsonNode)new JsonObject { ["text"] = l.Text, ["vector"] = new JsonArray([.. l.Vector.Select(v => (JsonNode)v)]) })]);

    private static Channel? Read(ChannelDoc doc)
    {
        try
        {
            var read = JsonNode.Parse(doc.Doc);
            return new Channel(
                doc.Key, doc.Name, ReadLines(read?["belongs"]), ReadLines(read?["doesNotBelong"]),
                read?["line"]?.GetValue<float>() ?? Channel.DefaultLine, read?["minCloseness"]?.GetValue<float>() ?? Channel.DefaultMinCloseness,
                read.Text("model") ?? "");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static List<ChannelLine> ReadLines(JsonNode? lines) =>
        [.. (lines as JsonArray ?? []).Select(l => new ChannelLine(
            l.Text("text") ?? "", [.. (l?["vector"] as JsonArray ?? []).Select(v => v!.GetValue<float>())]))];
}

/// <summary>Scores what is waiting, keeps the channels and the examples current, and drops what has aged out.</summary>
public sealed class ScoringWorker(
    Scorer scorer, IListeningStore store, IOptions<ListeningOptions> options, TimeProvider time, ILogger<ScoringWorker> log) : BackgroundService
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Trim = TimeSpan.FromHours(1);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);
    private const int Round = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // With listening off nothing is sent to be scored.
        if (!scorer.Ready || !options.Value.Enabled)
        {
            return;
        }
        DateTimeOffset? refreshed = null, trimmed = null;
        var prepared = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!prepared)
                {
                    await store.PrepareAsync(stoppingToken);
                    prepared = true;
                }
                var now = time.GetUtcNow();
                if (refreshed is null || now - refreshed > Refresh)
                {
                    await scorer.RefreshAsync(stoppingToken);
                    refreshed = now;
                }
                await scorer.ScoreWaitingAsync(Round, Wait, stoppingToken);
                await scorer.RescoreSomeAsync(stoppingToken);
                if (trimmed is null || now - trimmed > Trim)
                {
                    await store.TrimAsync((now - options.Value.ChannelWindow).ToUnixTimeMilliseconds() * 1000, stoppingToken);
                    trimmed = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // The kind of fault and never its message, which can carry a post's words.
                log.LogWarning("Scoring stopped for a round: {Fault}", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
