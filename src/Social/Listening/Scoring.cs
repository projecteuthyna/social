using System.Numerics.Tensors;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Listening;

/// <summary>One line of what the feed is for, or isn't, with its vector.</summary>
public sealed record TopicLine(string Text, float[] Vector);

/// <summary>
/// What the feed is for, in plain words: lines describing what belongs and
/// lines describing what doesn't, and the line a score is read against. A post
/// scored under <paramref name="Line"/> is one the scoring would leave out, and
/// with <paramref name="Filtering"/> the feed does leave it out.
/// </summary>
public sealed record Topic(IReadOnlyList<TopicLine> More, IReadOnlyList<TopicLine> Less, float Line, string Model, bool Filtering = false)
{
    /// <summary>
    /// Where the scoring starts before anyone has said otherwise. The lines say
    /// what a thing is and never what it isn't: to the model, "nothing to do
    /// with government" is a sentence about government.
    /// </summary>
    public static readonly (string[] More, string[] Less) Default =
    (
        [
            "Congress: bills, votes, hearings, committees, senators and representatives.",
            "The federal government: the president, the White House, federal agencies, executive orders and regulations.",
            "The Supreme Court and federal courts ruling on laws and on what the government does.",
            "Elections, campaigns, political parties and voting in the United States.",
            "Public policy in the United States: the budget, taxes, health care, immigration, defense, energy and education.",
        ],
        [
            "Sports: games, scores, teams, players and tournaments.",
            "Entertainment and celebrities: film, television, music, awards and gossip.",
            "Lifestyle: food, travel, fashion, pets and human interest stories.",
            "Business: company earnings, stock prices, mergers and product launches.",
            "Science, technology, arts and culture.",
            "Crime, accidents, weather and natural disasters.",
        ]
    );
}

/// <summary>What the scoring says of one post, and the examples that say it.</summary>
/// <param name="Score">How much more the post is like what belongs than like what doesn't. Under the line, it would be left out.</param>
public sealed record Verdict(float Score, IReadOnlyList<Near> More, IReadOnlyList<Near> Less);

/// <summary>An example a post was close to: a post a viewer's signal spoke for, or a line of the topic.</summary>
public sealed record Near(string? PostUri, string? TopicLine, float Similarity);

/// <summary>
/// How often the scoring agrees with what viewers said, each post scored
/// without counting its own signal.
/// </summary>
public sealed record Agreement(int MarkedLess, int LessLeftOut, int MarkedMore, int MoreKept);

/// <summary>
/// Scores each post on the feed for whether it belongs there. A post's words
/// become a vector; the score is how close that vector is to the nearest
/// examples of what belongs, less how close it is to the nearest examples of
/// what doesn't. The examples are the lines of the topic and the posts
/// viewers' signals speak for, so a "show less" counts from the next post on.
/// </summary>
public sealed class Scorer(IListeningStore store, IEmbedder embedder, Bluesky bluesky, TimeProvider time)
{
    /// <summary>How many of the nearest examples on each side a score is taken from.</summary>
    public const int Nearest = 3;
    private const int Round = 50;
    private const int RescoreBatch = 200;

    private readonly Lock gate = new();
    private Topic? topic;
    private IReadOnlyList<Example> examples = [];
    private Topic? defaults;
    private bool rescoring;
    private string? rescoredThrough;

    public bool Ready => embedder.Ready;

    /// <summary>The topic as last read. Null until the first <see cref="RefreshAsync"/>, or with no model.</summary>
    public Topic? Topic => topic;

    public IReadOnlyList<Example> Examples => examples;

    /// <summary>The line a score is read against: the posts under it are the ones Euthyna Not shows.</summary>
    public float Line => topic?.Line ?? 0;

    /// <summary>Whether the feed leaves out the posts scored under the line. Off until the topic is read, and with no model.</summary>
    public bool Filtering => topic?.Filtering ?? false;

    /// <summary>Whether posts scored before the topic changed are still being scored again.</summary>
    public bool Rescoring => rescoring;

    /// <summary>Reads the topic and the examples again.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!embedder.Ready)
        {
            return;
        }
        var read = Read(await store.TopicAsync(cancellationToken));
        if (read is null)
        {
            // Never set: where the scoring starts.
            read = defaults ??= Embedded(Listening.Topic.Default.More, Listening.Topic.Default.Less, 0);
        }
        else if (read.Model != embedder.Model)
        {
            // Set with another model: the words stand, and are read again.
            read = Embedded([.. read.More.Select(l => l.Text)], [.. read.Less.Select(l => l.Text)], read.Line) with { Filtering = read.Filtering };
        }
        var found = await store.ExamplesAsync(cancellationToken);
        lock (gate)
        {
            topic = read;
            examples = found;
        }
    }

    /// <summary>Scores a vector against the examples, leaving out the example for <paramref name="notCounting"/>.</summary>
    public Verdict Judge(float[] vector, string? notCounting = null)
    {
        var (current, known) = (topic ?? throw new InvalidOperationException("The topic hasn't been read."), examples);
        var more = Closest(vector, current.More, known, true, notCounting);
        var less = Closest(vector, current.Less, known, false, notCounting);
        return new Verdict(Mean(more) - Mean(less), more, less);
    }

    private static float Mean(IReadOnlyList<Near> near) => near.Count == 0 ? 0 : near.Average(n => n.Similarity);

    private static List<Near> Closest(float[] vector, IReadOnlyList<TopicLine> lines, IReadOnlyList<Example> known, bool more, string? notCounting)
    {
        var near = new List<Near>(lines.Count + known.Count);
        foreach (var line in lines)
        {
            near.Add(new Near(null, line.Text, TensorPrimitives.Dot(vector, line.Vector)));
        }
        foreach (var example in known)
        {
            if (example.More == more && example.PostUri != notCounting && example.Vector.Length == vector.Length)
            {
                near.Add(new Near(example.PostUri, null, TensorPrimitives.Dot(vector, example.Vector)));
            }
        }
        near.Sort((a, b) => b.Similarity.CompareTo(a.Similarity));
        return near.Count > Nearest ? near[..Nearest] : near;
    }

    /// <summary>
    /// Scores posts on the feed that have no score: asks Bluesky for them, reads
    /// their words, and keeps the vector and the score. Returns how many it took.
    /// </summary>
    public async Task<int> ScoreWaitingAsync(CancellationToken cancellationToken)
    {
        if (!embedder.Ready || topic is null)
        {
            return 0;
        }
        var waiting = await store.UnscoredAsync(Round, cancellationToken);
        var scores = new List<PostScore>();
        foreach (var batch in waiting.Chunk(25))
        {
            var answer = await bluesky.ReadAsync(
                "app.bsky.feed.getPosts?" + string.Join('&', batch.Select(u => "uris=" + Uri.EscapeDataString(u))), cancellationToken);
            if (!answer.Ok || answer.Body?["posts"] is not JsonArray posts)
            {
                // Bluesky didn't answer: these wait for the next round.
                continue;
            }
            var words = posts.Where(p => p.Text("uri") is not null).ToDictionary(p => p.Text("uri")!, PostWords.Of, StringComparer.Ordinal);
            foreach (var uri in batch)
            {
                // A post Bluesky no longer has, or one with no words, is kept without a score so it isn't asked for again.
                var vector = words.GetValueOrDefault(uri) is { Length: > 0 } text ? Embed(text) : null;
                scores.Add(new PostScore(uri, embedder.Model, vector, vector is null ? null : Judge(vector, uri).Score, time.GetUtcNow()));
            }
        }
        await store.ScoreAsync(scores, cancellationToken);
        return scores.Count;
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

    /// <summary>Sets what the feed is for. Posts already scored are scored again, a batch at a time, by <see cref="RescoreSomeAsync"/>.</summary>
    public async Task<Topic> SetTopicAsync(IReadOnlyList<string> more, IReadOnlyList<string> less, float? line, CancellationToken cancellationToken)
    {
        if (!embedder.Ready)
        {
            throw new CheckProblem("This copy of the service has no embedding model, so it scores nothing and the topic wasn't changed.");
        }
        var set = Embedded(more, less, line ?? Line) with { Filtering = Filtering };
        await store.SaveTopicAsync(Write(set), cancellationToken);
        lock (gate)
        {
            topic = set;
            (rescoring, rescoredThrough) = (true, null);
        }
        return set;
    }

    /// <summary>Switches filtering on or off: whether the feed leaves out the posts scored under the line.</summary>
    public async Task SetFilteringAsync(bool on, CancellationToken cancellationToken)
    {
        if (!embedder.Ready)
        {
            throw new CheckProblem("This copy of the service has no embedding model, so it scores nothing and can't filter.");
        }
        await RefreshAsync(cancellationToken);
        var set = topic! with { Filtering = on };
        await store.SaveTopicAsync(Write(set), cancellationToken);
        lock (gate)
        {
            topic = set;
        }
    }

    /// <summary>Scores again a batch of the posts scored before the topic changed. False when there is none left.</summary>
    public async Task<bool> RescoreSomeAsync(CancellationToken cancellationToken)
    {
        if (!rescoring || topic is null)
        {
            return false;
        }
        var batch = await store.ScoresAfterAsync(rescoredThrough, RescoreBatch, cancellationToken);
        await store.ScoreAsync(
            [.. batch.Where(s => s.Vector is not null).Select(s => s with { Score = Judge(s.Vector!, s.PostUri).Score })], cancellationToken);
        lock (gate)
        {
            if (batch.Count < RescoreBatch)
            {
                (rescoring, rescoredThrough) = (false, null);
            }
            else
            {
                rescoredThrough = batch[^1].PostUri;
            }
        }
        return rescoring;
    }

    /// <summary>How the scoring does on the posts viewers have spoken for, each scored as if its own signal hadn't been given.</summary>
    public Agreement Agreement()
    {
        var (current, known) = (topic, examples);
        if (current is null)
        {
            return new Agreement(0, 0, 0, 0);
        }
        int less = 0, leftOut = 0, more = 0, keptIn = 0;
        foreach (var example in known)
        {
            var under = Judge(example.Vector, example.PostUri).Score < current.Line;
            if (example.More)
            {
                more++;
                keptIn += under ? 0 : 1;
            }
            else
            {
                less++;
                leftOut += under ? 1 : 0;
            }
        }
        return new Agreement(less, leftOut, more, keptIn);
    }

    private Topic Embedded(IReadOnlyList<string> more, IReadOnlyList<string> less, float line) => new(
        [.. more.Select(t => new TopicLine(t, embedder.Embed(t)))], [.. less.Select(t => new TopicLine(t, embedder.Embed(t)))],
        line, embedder.Model);

    private static string Write(Topic topic) => new JsonObject
    {
        ["model"] = topic.Model,
        ["line"] = topic.Line,
        ["filtering"] = topic.Filtering,
        ["more"] = Lines(topic.More),
        ["less"] = Lines(topic.Less),
    }.ToJsonString();

    private static JsonArray Lines(IReadOnlyList<TopicLine> lines) => new(
        [.. lines.Select(l => (JsonNode)new JsonObject { ["text"] = l.Text, ["vector"] = new JsonArray([.. l.Vector.Select(v => (JsonNode)v)]) })]);

    private static Topic? Read(string? doc)
    {
        if (doc is null)
        {
            return null;
        }
        try
        {
            var read = JsonNode.Parse(doc);
            return new Topic(
                ReadLines(read?["more"]), ReadLines(read?["less"]),
                read?["line"]?.GetValue<float>() ?? 0, read.Text("model") ?? "", read?["filtering"]?.GetValue<bool>() ?? false);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static List<TopicLine> ReadLines(JsonNode? lines) =>
        [.. (lines as JsonArray ?? []).Select(l => new TopicLine(
            l.Text("text") ?? "", [.. (l?["vector"] as JsonArray ?? []).Select(v => v!.GetValue<float>())]))];
}

/// <summary>
/// The words of a post, as the scoring reads them: what its author wrote, the
/// title and description of the link it carries, the descriptions of its
/// images, and the words of a post it quotes. A news account's post is often a
/// few words and a link, and the link's card says what the story is.
/// </summary>
public static class PostWords
{
    /// <param name="post">A post as Bluesky's getPosts gives it.</param>
    public static string Of(JsonNode? post)
    {
        var words = new StringBuilder();
        Add(words, post.Text("record", "text"));
        Card(words, post?["record"]?["embed"]);
        // A quoted post comes with the post that quotes it, under the view's embed.
        var quoted = post?["embed"]?["record"];
        Add(words, quoted.Text("value", "text") ?? quoted.Text("record", "value", "text"));
        return words.ToString();
    }

    private static void Card(StringBuilder words, JsonNode? embed)
    {
        if (embed is null)
        {
            return;
        }
        Add(words, embed.Text("external", "title"));
        Add(words, embed.Text("external", "description"));
        foreach (var image in embed["images"] as JsonArray ?? [])
        {
            Add(words, image.Text("alt"));
        }
        // A quote that also carries a link or images holds them one level down.
        Card(words, embed["media"]);
    }

    private static void Add(StringBuilder words, string? more)
    {
        if (!string.IsNullOrWhiteSpace(more))
        {
            words.Append(words.Length > 0 ? "\n" : "").Append(more.Trim());
        }
    }
}

/// <summary>Keeps the scores up to date: scores what is waiting, and reads the examples again as signals arrive.</summary>
public sealed class ScoringWorker(
    Scorer scorer, IListeningStore store, IOptions<ListeningOptions> options, TimeProvider time, ILogger<ScoringWorker> log) : BackgroundService
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Trim = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Scoring asks Bluesky for each post's words, so it runs where the stream is read.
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
                await scorer.ScoreWaitingAsync(stoppingToken);
                await scorer.RescoreSomeAsync(stoppingToken);
                if (trimmed is null || now - trimmed > Trim)
                {
                    await store.TrimScoresAsync(stoppingToken);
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
            }
            await Task.Delay(options.Value.ScoreEvery, time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
