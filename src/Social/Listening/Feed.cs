using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Listening;

/// <summary>
/// The Euthyna Feed: the posts of the accounts on our follow list, newest
/// first, published as a Bluesky feed. Bluesky asks this service for a page
/// of post addresses and shows the posts itself.
/// </summary>
public sealed class Feed(
    IListeningStore store, FeedViewers viewers, Bluesky bluesky,
    IOptions<ListeningOptions> options, IOptions<PostingOptions> posting, TimeProvider time)
{
    public const string Collection = "app.bsky.feed.generator";
    private static readonly TimeSpan KeepViewers = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim resolving = new(1, 1);
    private (IReadOnlySet<string> Dids, DateTimeOffset At)? allowed;

    /// <summary>Our Bluesky account, which the feed's record is on.</summary>
    public Account? Account => posting.Value.AllAccounts().FirstOrDefault(a => a.Platform == "bluesky" && a.Id.Length > 0);

    public string Key => options.Value.FeedKey;

    /// <summary>The feed's address on Bluesky, or null when no Bluesky account is configured.</summary>
    public string? Uri => Account is { } account ? $"at://{account.Id}/{Collection}/{Key}" : null;

    /// <summary>Where a person opens the feed.</summary>
    public string? Url => Account is { } account ? $"https://bsky.app/profile/{account.Handle}/feed/{Key}" : null;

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

    /// <summary>A page of the feed as Bluesky wants it: post addresses, and a bookmark when there is more.</summary>
    public async Task<JsonObject> PageAsync(int limit, string? cursor, CancellationToken cancellationToken)
    {
        long? beforeUs = null, beforeId = null;
        if (cursor?.Split(':') is [var us, var id]
            && long.TryParse(us, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedUs)
            && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId))
        {
            (beforeUs, beforeId) = (parsedUs, parsedId);
        }
        var floor = (time.GetUtcNow() - options.Value.FeedWindow).ToUnixTimeMilliseconds() * 1000;
        var entries = (await store.PageAsync(limit, beforeUs, beforeId, cancellationToken)).Where(e => e.AtUs >= floor).ToList();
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

    /// <summary>Writes the feed's record on our account: its name, its description, and this service as where to ask.</summary>
    public async Task PublishAsync(string host, string name, string description, CancellationToken cancellationToken)
    {
        var account = Account ?? throw new CheckProblem("No Bluesky account is set up for the service, so there is nowhere to publish the feed.");
        await bluesky.PutRecordAsync(account, Collection, Key, new JsonObject
        {
            ["$type"] = Collection,
            ["did"] = ServiceDid(host),
            ["displayName"] = name,
            ["description"] = description,
            ["createdAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        }, cancellationToken);
    }

    /// <summary>What Bluesky says of the feed's record: the service it points at, or null when there is no record.</summary>
    public async Task<(string? ServiceDid, string? Name, bool Online)?> PublishedAsync(CancellationToken cancellationToken)
    {
        if (Uri is not { } uri)
        {
            return null;
        }
        var answer = await bluesky.ReadAsync(
            $"app.bsky.feed.getFeedGenerator?feed={System.Uri.EscapeDataString(uri)}", cancellationToken, missingIsAnAnswer: true);
        return answer.Ok
            ? (answer.Body.Text("view", "did"), answer.Body.Text("view", "displayName"),
               answer.Body is JsonObject body && body["isOnline"] is JsonValue online && online.TryGetValue<bool>(out var up) && up)
            : null;
    }
}

/// <summary>The three addresses Bluesky's network asks a feed's service for.</summary>
public static class FeedEndpoints
{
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
            ["feeds"] = feed.Uri is { } uri ? new JsonArray(new JsonObject { ["uri"] = uri }) : [],
        }));

        app.MapGet("/xrpc/app.bsky.feed.getFeedSkeleton", async (
            HttpRequest request, Feed feed, FeedViewers viewers, int? limit, string? cursor, CancellationToken cancellationToken) =>
        {
            var asked = request.Query["feed"].ToString();
            if (feed.Uri is null || asked != feed.Uri)
            {
                return Results.Json(new JsonObject { ["error"] = "UnknownFeed", ["message"] = "This service doesn't serve that feed." }, statusCode: 400);
            }
            var viewer = await viewers.ViewerAsync(request.Headers.Authorization, Feed.ServiceDid(request.Host.Host), cancellationToken);
            if (viewer is null || !await feed.AnswersAsync(viewer, cancellationToken))
            {
                // The feed exists for everyone and has posts only for the viewers it is for.
                return Results.Json(new JsonObject { ["feed"] = new JsonArray() });
            }
            return Results.Json(await feed.PageAsync(Math.Clamp(limit ?? 50, 1, 100), cursor, cancellationToken));
        });
    }
}
