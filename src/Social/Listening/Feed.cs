using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Listening;

/// <summary>
/// The Euthyna Feed: the posts of the accounts on our follow list, newest
/// first, published as a Bluesky feed. Bluesky asks this service for a page
/// of post addresses and shows the posts itself. Beside it is Euthyna Not, a
/// second feed of the same posts' subset that the scoring would leave out.
/// </summary>
public sealed class Feed(
    IListeningStore store, FeedViewers viewers, Bluesky bluesky,
    IOptions<ListeningOptions> options, IOptions<PostingOptions> posting, TimeProvider time)
{
    public const string Collection = "app.bsky.feed.generator";
    /// <summary>What every event Bluesky's app reports starts with; the rest is its name, such as requestMore.</summary>
    public const string Events = "app.bsky.feed.defs#";
    private const int MaxPostUri = 512;
    private const int MaxEvent = 64;
    private static readonly TimeSpan KeepViewers = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim resolving = new(1, 1);
    private (IReadOnlySet<string> Dids, DateTimeOffset At)? allowed;

    /// <summary>Our Bluesky account, which the feed's record is on.</summary>
    public Account? Account => posting.Value.AllAccounts().FirstOrDefault(a => a.Platform == "bluesky" && a.Id.Length > 0);

    public string Key => options.Value.FeedKey;

    /// <summary>The record key of Euthyna Not.</summary>
    public string NotKey => options.Value.NotFeedKey;

    /// <summary>Whether the feed leaves out the posts scored under the line.</summary>
    public bool Filtering => options.Value.Filtering;

    /// <summary>The feed's address on Bluesky, or null when no Bluesky account is configured.</summary>
    public string? Uri => UriOf(Key);

    /// <summary>Where a person opens the feed.</summary>
    public string? Url => UrlOf(Key);

    public string? NotUri => UriOf(NotKey);

    public string? NotUrl => UrlOf(NotKey);

    private string? UriOf(string key) => Account is { } account ? $"at://{account.Id}/{Collection}/{key}" : null;

    private string? UrlOf(string key) => Account is { } account ? $"https://bsky.app/profile/{account.Handle}/feed/{key}" : null;

    /// <summary>The service's own identity on Bluesky's network, which is its hostname.</summary>
    public static string ServiceDid(string host) => "did:web:" + host;

    /// <summary>Whether this viewer is one the feed answers.</summary>
    public async Task<bool> AnswersAsync(string viewerDid, CancellationToken cancellationToken)
    {
        if (viewers.Allowed.Count == 0)
        {
            return false;
        }
        if (allowed is not { } known || time.GetUtcNow() - known.At > KeepViewers)
        {
            await resolving.WaitAsync(cancellationToken);
            try
            {
                if (allowed is not { } again || time.GetUtcNow() - again.At > KeepViewers)
                {
                    var dids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var viewer in viewers.Allowed)
                    {
                        if (viewer.StartsWith("did:", StringComparison.Ordinal))
                        {
                            dids.Add(viewer);
                            continue;
                        }
                        var answer = await bluesky.ReadAsync(
                            $"com.atproto.identity.resolveHandle?handle={System.Uri.EscapeDataString(viewer)}", cancellationToken, missingIsAnAnswer: true);
                        if (answer.Ok && answer.Body.Text("did") is { } did)
                        {
                            dids.Add(did);
                        }
                    }
                    allowed = (dids, time.GetUtcNow());
                }
            }
            finally
            {
                resolving.Release();
            }
        }
        return allowed!.Value.Dids.Contains(viewerDid);
    }

    /// <summary>
    /// A page of the feed as Bluesky wants it: post addresses, and a bookmark when there is more.
    /// With <paramref name="below"/>, a page of Euthyna Not: only the posts scored under that line. With
    /// <paramref name="notBelow"/>, a page of the feed with filtering on: every post but those.
    /// </summary>
    public async Task<JsonObject> PageAsync(
        int limit, string? cursor, CancellationToken cancellationToken, float? below = null, float? notBelow = null)
    {
        long? beforeUs = null, beforeId = null;
        if (cursor?.Split(':') is [var us, var id]
            && long.TryParse(us, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedUs)
            && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId))
        {
            (beforeUs, beforeId) = (parsedUs, parsedId);
        }
        var floor = (time.GetUtcNow() - options.Value.FeedWindow).ToUnixTimeMilliseconds() * 1000;
        var entries = (await store.PageAsync(limit, beforeUs, beforeId, cancellationToken, below, notBelow: notBelow)).Where(e => e.AtUs >= floor).ToList();
        var page = new JsonObject
        {
            ["feed"] = new JsonArray([.. entries.Select(e =>
            {
                var item = new JsonObject { ["post"] = e.PostUri };
                if (e.RepostUri is not null)
                {
                    item["reason"] = new JsonObject { ["$type"] = "app.bsky.feed.defs#skeletonReasonRepost", ["repost"] = e.RepostUri };
                }
                return (JsonNode)item;
            })]),
        };
        if (entries.Count == limit)
        {
            page["cursor"] = string.Create(CultureInfo.InvariantCulture, $"{entries[^1].AtUs}:{entries[^1].Id}");
        }
        return page;
    }

    /// <summary>
    /// Keeps what the app reports a viewer did with posts: "show more like
    /// this" and "show less like this", and which posts were seen, opened,
    /// liked, reposted, replied to, quoted and shared. Bluesky can add events,
    /// so any event named the way its own are is kept. A batch that names
    /// another feed is not ours to keep. Returns how many were kept.
    /// </summary>
    public async Task<int> SignalAsync(string viewerDid, JsonNode? body, CancellationToken cancellationToken)
    {
        var signals = new List<FeedSignal>();
        if (body is JsonObject sent && sent["interactions"] is JsonArray interactions
            && (sent["feed"] is null || sent.Text("feed") is var from && (from == Uri || from == NotUri)))
        {
            foreach (var interaction in interactions)
            {
                if (interaction.Text("event") is { } named && named.StartsWith(Events, StringComparison.Ordinal)
                    && named[Events.Length..] is { Length: > 0 and <= MaxEvent } happened && happened.All(char.IsAsciiLetterOrDigit)
                    && interaction.Text("item") is { Length: <= MaxPostUri } post
                    && post.StartsWith("at://did:", StringComparison.Ordinal) && post.Contains("/app.bsky.feed.post/", StringComparison.Ordinal))
                {
                    var view = interaction.Text("viewContext") is { Length: > 0 and <= MaxEvent } where && where.All(char.IsAsciiLetterOrDigit)
                        ? where
                        : null;
                    signals.Add(new FeedSignal(viewerDid, post, happened, view, time.GetUtcNow()));
                }
            }
        }
        await store.SignalAsync(signals, cancellationToken);
        return signals.Count;
    }

    /// <summary>
    /// Writes the feed's record on our account: its name, its description, this
    /// service as where to ask, and that the service takes viewers' signals.
    /// </summary>
    public async Task PublishAsync(string host, string name, string description, CancellationToken cancellationToken, bool not = false)
    {
        var account = Account ?? throw new CheckProblem("No Bluesky account is set up for the service, so there is nowhere to publish the feed.");
        await bluesky.PutRecordAsync(account, Collection, not ? NotKey : Key, new JsonObject
        {
            ["$type"] = Collection,
            ["did"] = ServiceDid(host),
            ["displayName"] = name,
            ["description"] = description,
            ["acceptsInteractions"] = true,
            ["createdAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        }, cancellationToken);
    }

    /// <summary>What Bluesky says of the feed's record, or null when there is no record.</summary>
    public async Task<PublishedFeed?> PublishedAsync(CancellationToken cancellationToken, bool not = false)
    {
        if ((not ? NotUri : Uri) is not { } uri)
        {
            return null;
        }
        var answer = await bluesky.ReadAsync(
            $"app.bsky.feed.getFeedGenerator?feed={System.Uri.EscapeDataString(uri)}", cancellationToken, missingIsAnAnswer: true);
        return answer.Ok
            ? new PublishedFeed(
                answer.Body.Text("view", "did"), answer.Body.Text("view", "displayName"), answer.Body.Text("view", "description"),
                Flag(answer.Body, "isOnline"), Flag(answer.Body?["view"], "acceptsInteractions"))
            : null;
    }

    private static bool Flag(JsonNode? node, string name) =>
        node is JsonObject found && found[name] is JsonValue value && value.TryGetValue<bool>(out var set) && set;
}

/// <param name="ServiceDid">The service the record points at.</param>
/// <param name="Online">Whether Bluesky reached that service when it last looked.</param>
/// <param name="TakesSignals">Whether the record says the service takes "show more" and "show less".</param>
public sealed record PublishedFeed(string? ServiceDid, string? Name, string? Description, bool Online, bool TakesSignals);

/// <summary>The addresses Bluesky's network asks a feed's service for, and the one it brings viewers' signals to.</summary>
public static class FeedEndpoints
{
    private const int MaxInteractions = 256 * 1024;

    public static void MapFeed(this WebApplication app)
    {
        // Who this service is, to Bluesky: its hostname, and that it serves feeds.
        app.MapGet("/.well-known/did.json", (HttpRequest request) => Results.Json(new JsonObject
        {
            ["@context"] = new JsonArray("https://www.w3.org/ns/did/v1"),
            ["id"] = Feed.ServiceDid(request.Host.Host),
            ["service"] = new JsonArray(new JsonObject
            {
                ["id"] = "#bsky_fg",
                ["type"] = "BskyFeedGenerator",
                ["serviceEndpoint"] = $"https://{request.Host.Host}",
            }),
        }));

        app.MapGet("/xrpc/app.bsky.feed.describeFeedGenerator", (HttpRequest request, Feed feed) => Results.Json(new JsonObject
        {
            ["did"] = Feed.ServiceDid(request.Host.Host),
            ["feeds"] = feed.Uri is { } uri ? new JsonArray(new JsonObject { ["uri"] = uri }, new JsonObject { ["uri"] = feed.NotUri }) : [],
        }));

        app.MapGet("/xrpc/app.bsky.feed.getFeedSkeleton", async (
            HttpRequest request, Feed feed, FeedViewers viewers, Scorer scorer, int? limit, string? cursor, CancellationToken cancellationToken) =>
        {
            var asked = request.Query["feed"].ToString();
            if (feed.Uri is null || (asked != feed.Uri && asked != feed.NotUri))
            {
                return Results.Json(new JsonObject { ["error"] = "UnknownFeed", ["message"] = "This service doesn't serve that feed." }, statusCode: 400);
            }
            var viewer = await viewers.ViewerAsync(
                request.Headers.Authorization, Feed.ServiceDid(request.Host.Host), FeedViewers.Skeleton, cancellationToken);
            if (viewer is null || !await feed.AnswersAsync(viewer, cancellationToken))
            {
                // The feed exists for everyone and has posts only for the viewers it is for.
                return Results.Json(new JsonObject { ["feed"] = new JsonArray() });
            }
            // Euthyna Not is the posts scored under the line. The feed itself is every post but those, or with
            // filtering off or no model, every post.
            var not = asked == feed.NotUri;
            return Results.Json(await feed.PageAsync(
                Math.Clamp(limit ?? 50, 1, 100), cursor, cancellationToken,
                not ? scorer.Line : null, !not && feed.Filtering && scorer.Ready ? scorer.Line : null));
        });

        // What viewers did with the feed's posts, as the app reports it, in batches.
        app.MapPost("/xrpc/app.bsky.feed.sendInteractions", async (
            HttpRequest request, Feed feed, FeedViewers viewers, CancellationToken cancellationToken) =>
        {
            JsonNode? body;
            try
            {
                // A batch is small; one that isn't is not from the app.
                var bytes = new byte[MaxInteractions + 1];
                var read = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken);
                if (read > MaxInteractions)
                {
                    return Results.Json(new JsonObject { ["error"] = "InvalidRequest", ["message"] = "That is too much to send at once." }, statusCode: 413);
                }
                body = JsonNode.Parse(bytes.AsSpan(0, read));
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.Json(new JsonObject { ["error"] = "InvalidRequest", ["message"] = "The request isn't JSON." }, statusCode: 400);
            }
            var viewer = await viewers.ViewerAsync(
                request.Headers.Authorization, Feed.ServiceDid(request.Host.Host), FeedViewers.Interactions, cancellationToken);
            if (viewer is not null && await feed.AnswersAsync(viewer, cancellationToken))
            {
                await feed.SignalAsync(viewer, body, cancellationToken);
            }
            // Anyone else is answered the same, and nothing of theirs is kept.
            return Results.Json(new JsonObject());
        });
    }
}
