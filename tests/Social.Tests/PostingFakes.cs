using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Social.Posting;

namespace Social.Tests;

/// <summary>A clock a test moves by hand.</summary>
public sealed class Clock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Pass(TimeSpan time) => Now += time;
}

public sealed class FakeSecrets : ISecretStore
{
    public Dictionary<string, StoredSecret> Secrets { get; } = [];
    public List<string> Reads { get; } = [];

    public Task<StoredSecret> GetAsync(string name, CancellationToken cancellationToken)
    {
        Reads.Add(name);
        return Secrets.TryGetValue(name, out var secret)
            ? Task.FromResult(secret)
            : throw new SignInFailed("The service couldn't read this account's credential in the key vault.");
    }

    public Task SetAsync(string name, string value, CancellationToken cancellationToken)
    {
        Secrets[name] = new StoredSecret(value, DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }
}

public sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>
/// Stand-ins for Bluesky, Facebook, Threads and the pages posts link to. They
/// behave as the platforms' contracts say, over made-up accounts and posts.
/// </summary>
public sealed class FakeWorld : HttpMessageHandler
{
    private readonly Lock gate = new();
    private int ids;

    public List<(string Method, string Url, string? Authorization)> Calls { get; } = [];

    // The web: pages with cards, and pictures.
    public Dictionary<string, string> Pages { get; } = [];
    public Dictionary<string, byte[]> Pictures { get; } = [];

    // Bluesky.
    public Dictionary<string, string> Handles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, JsonObject> BlueskyPosts { get; } = [];
    public List<JsonObject> BlueskyRecords { get; } = [];

    /// <summary>Our reposts, likes and follows: the record made, by collection and what it is of.</summary>
    public Dictionary<(string Collection, string Subject), string> BlueskyActs { get; } = [];
    public bool BlueskyHidesViewer { get; set; }
    public List<int> BlueskyBlobs { get; } = [];
    public int BlueskySessions { get; private set; }
    public bool ExpireBlueskySessionOnce { get; set; }
    public Func<HttpResponseMessage?>? OnBlueskyCreate { get; set; }
    public JsonArray BlueskyFeed { get; } = [];

    /// <summary>Records written at a key we chose, by collection and key.</summary>
    public Dictionary<(string Collection, string Rkey), JsonObject> BlueskyPut { get; } = [];

    // Facebook.
    public List<Dictionary<string, string>> FacebookPosts { get; } = [];
    public List<Dictionary<string, string>> FacebookPhotos { get; } = [];
    public JsonArray FacebookFeed { get; } = [];

    // Threads.
    public List<Dictionary<string, string>> ThreadsContainers { get; } = [];
    public List<string> ThreadsPublished { get; } = [];
    public JsonArray ThreadsOwn { get; } = [];
    public int ThreadsRefreshes { get; private set; }

    public static string Page(string title, string description = "A made-up description.", string? image = null) =>
        $"""
        <html><head>
        <meta property="og:title" content="{title}">
        <meta content="{description}" property="og:description">
        {(image is null ? "" : $"<meta property='og:image' content='{image}'>")}
        </head><body></body></html>
        """;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (gate)
        {
            Calls.Add((request.Method.Method, uri.ToString(), request.Headers.Authorization?.ToString()));
            return uri.Host switch
            {
                "bsky.social" => Pds(request, uri, body, bytes),
                "api.bsky.app" => AppView(uri),
                "graph.facebook.com" => FacebookGraph(request, uri, body),
                "graph.threads.net" => ThreadsGraph(request, uri, body),
                _ => Web(uri),
            };
        }
    }

    private HttpResponseMessage Web(Uri uri)
    {
        var url = uri.ToString();
        if (Pictures.TryGetValue(url, out var picture))
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(picture) };
            response.Content.Headers.ContentType = new("image/png");
            return response;
        }
        // A page is the same page whatever tag is on its link.
        var untagged = url.Replace("?via=bsky", "").Replace("?via=threads", "").Replace("?via=facebook", "");
        return Pages.TryGetValue(untagged, out var page)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/html") }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage BlueskyError(HttpStatusCode status, string error, string message = "") =>
        Json(new JsonObject { ["error"] = error, ["message"] = message }, status);

    private HttpResponseMessage Pds(HttpRequestMessage request, Uri uri, string body, byte[] bytes)
    {
        var method = uri.AbsolutePath["/xrpc/".Length..];
        var token = request.Headers.Authorization?.Parameter;
        switch (method)
        {
            case "com.atproto.server.createSession":
                var sent = JsonNode.Parse(body)!;
                if (sent["password"]?.GetValue<string>() != "made-up-app-password")
                {
                    return BlueskyError(HttpStatusCode.Unauthorized, "AuthenticationRequired", "Invalid identifier or password");
                }
                BlueskySessions++;
                return Json(new JsonObject
                {
                    ["did"] = "did:plc:us", ["accessJwt"] = $"access-{BlueskySessions}", ["refreshJwt"] = $"refresh-{BlueskySessions}",
                });
            case "com.atproto.server.refreshSession":
                if (token is null || !token.StartsWith("refresh-", StringComparison.Ordinal))
                {
                    return BlueskyError(HttpStatusCode.BadRequest, "ExpiredToken");
                }
                BlueskySessions++;
                return Json(new JsonObject
                {
                    ["did"] = "did:plc:us", ["accessJwt"] = $"access-{BlueskySessions}", ["refreshJwt"] = $"refresh-{BlueskySessions}",
                });
        }
        if (token is null || !token.StartsWith("access-", StringComparison.Ordinal))
        {
            return BlueskyError(HttpStatusCode.Unauthorized, "AuthenticationRequired");
        }
        if (ExpireBlueskySessionOnce)
        {
            ExpireBlueskySessionOnce = false;
            return BlueskyError(HttpStatusCode.BadRequest, "ExpiredToken", "Token has expired");
        }
        switch (method)
        {
            case "com.atproto.repo.uploadBlob":
                BlueskyBlobs.Add(bytes.Length);
                return Json(new JsonObject
                {
                    ["blob"] = new JsonObject
                    {
                        ["$type"] = "blob", ["ref"] = new JsonObject { ["$link"] = $"blob-{BlueskyBlobs.Count}" },
                        ["mimeType"] = request.Content!.Headers.ContentType!.MediaType, ["size"] = bytes.Length,
                    },
                });
            case "com.atproto.repo.putRecord":
                var put = JsonNode.Parse(body)!;
                BlueskyPut[(put["collection"]!.GetValue<string>(), put["rkey"]!.GetValue<string>())] = put["record"]!.DeepClone().AsObject();
                return Json(new JsonObject
                {
                    ["uri"] = $"at://did:plc:us/{put["collection"]}/{put["rkey"]}", ["cid"] = "cid-put",
                });
            case "com.atproto.repo.createRecord":
                if (OnBlueskyCreate?.Invoke() is { } instead)
                {
                    return instead;
                }
                var record = JsonNode.Parse(body)!["record"]!.AsObject();
                var collection = JsonNode.Parse(body)!["collection"]!.GetValue<string>();
                if (collection != "app.bsky.feed.post")
                {
                    var of = record["subject"] is JsonObject strong ? strong["uri"]!.GetValue<string>() : record["subject"]!.GetValue<string>();
                    var act = $"at://did:plc:us/{collection}/3act{++ids}";
                    BlueskyActs[(collection, of)] = act;
                    return Json(new JsonObject { ["uri"] = act, ["cid"] = "cid-act" });
                }
                BlueskyRecords.Add(record.DeepClone().AsObject());
                var rkey = $"3made{++ids}";
                var made = $"at://did:plc:us/app.bsky.feed.post/{rkey}";
                BlueskyPosts[made] = new JsonObject
                {
                    ["uri"] = made, ["cid"] = $"cid-{rkey}",
                    ["author"] = new JsonObject { ["did"] = "did:plc:us", ["handle"] = "projecteuthyna.com" },
                    ["record"] = record.DeepClone(),
                };
                return Json(new JsonObject { ["uri"] = made, ["cid"] = $"cid-{rkey}" });
            case "app.bsky.feed.getPosts" or "app.bsky.actor.getProfile" when BlueskyHidesViewer:
                return BlueskyError(HttpStatusCode.BadRequest, "InvalidRequest", "Not available to an app password");
            case "app.bsky.feed.getPosts":
                var wanted = HttpUtility.ParseQueryString(uri.Query)["uris"]!;
                if (!BlueskyPosts.TryGetValue(wanted, out var post))
                {
                    return Json(new JsonObject { ["posts"] = new JsonArray() });
                }
                var seen = post.DeepClone().AsObject();
                var viewer = new JsonObject();
                if (BlueskyActs.TryGetValue(("app.bsky.feed.like", wanted), out var liked))
                {
                    viewer["like"] = liked;
                }
                if (BlueskyActs.TryGetValue(("app.bsky.feed.repost", wanted), out var reposted))
                {
                    viewer["repost"] = reposted;
                }
                seen["viewer"] = viewer;
                return Json(new JsonObject { ["posts"] = new JsonArray(seen) });
            case "app.bsky.actor.getProfile":
                var who = HttpUtility.ParseQueryString(uri.Query)["actor"]!;
                var relation = new JsonObject();
                if (BlueskyActs.TryGetValue(("app.bsky.graph.follow", who), out var followed))
                {
                    relation["following"] = followed;
                }
                return Json(new JsonObject { ["did"] = who, ["viewer"] = relation });
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    /// <summary>A post by someone else, for ours to answer or quote.</summary>
    public string AddBlueskyPost(string handle, string rkey, string text, JsonObject? reply = null)
    {
        var did = Handles[handle];
        var uri = $"at://{did}/app.bsky.feed.post/{rkey}";
        var record = new JsonObject { ["text"] = text };
        if (reply is not null)
        {
            record["reply"] = reply;
        }
        BlueskyPosts[uri] = new JsonObject
        {
            ["uri"] = uri, ["cid"] = $"cid-{rkey}",
            ["author"] = new JsonObject { ["did"] = did, ["handle"] = handle }, ["record"] = record,
        };
        return $"https://bsky.app/profile/{handle}/post/{rkey}";
    }

    private HttpResponseMessage AppView(Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        switch (uri.AbsolutePath["/xrpc/".Length..])
        {
            case "com.atproto.identity.resolveHandle":
                return Handles.TryGetValue(query["handle"]!, out var did)
                    ? Json(new JsonObject { ["did"] = did })
                    : BlueskyError(HttpStatusCode.BadRequest, "InvalidRequest", "Unable to resolve handle");
            case "app.bsky.feed.getPosts":
                var posts = new JsonArray();
                foreach (var wanted in query.GetValues("uris") ?? [])
                {
                    if (BlueskyPosts.TryGetValue(wanted, out var post))
                    {
                        posts.Add(post.DeepClone());
                    }
                }
                return Json(new JsonObject { ["posts"] = posts });
            case "app.bsky.actor.getProfile":
                var actor = query["actor"]!;
                var known = Handles.FirstOrDefault(h => h.Key.Equals(actor, StringComparison.OrdinalIgnoreCase) || h.Value == actor);
                return known.Key is null
                    ? BlueskyError(HttpStatusCode.BadRequest, "InvalidRequest", "Profile not found")
                    : Json(new JsonObject
                    {
                        ["did"] = known.Value, ["handle"] = known.Key, ["displayName"] = "A made-up account",
                        ["description"] = "Made up for a test.",
                    });
            case "app.bsky.actor.getProfiles":
                // As Bluesky does: one name that isn't an account's fails the whole call.
                var profiles = new JsonArray();
                foreach (var one in query.GetValues("actors") ?? [])
                {
                    var match = Handles.FirstOrDefault(h => h.Key.Equals(one, StringComparison.OrdinalIgnoreCase) || h.Value == one);
                    if (match.Key is null)
                    {
                        return BlueskyError(HttpStatusCode.BadRequest, "InvalidRequest", "Profile not found");
                    }
                    profiles.Add(new JsonObject { ["did"] = match.Value, ["handle"] = match.Key, ["displayName"] = "A made-up account" });
                }
                return Json(new JsonObject { ["profiles"] = profiles });
            case "app.bsky.feed.getFeedGenerator":
                var feed = query["feed"]!;
                var record = BlueskyPut.FirstOrDefault(r => feed.EndsWith($"/{r.Key.Collection}/{r.Key.Rkey}", StringComparison.Ordinal)).Value;
                return record is null
                    ? BlueskyError(HttpStatusCode.BadRequest, "InvalidRequest", "could not find feed")
                    : Json(new JsonObject
                    {
                        ["view"] = new JsonObject
                        {
                            ["uri"] = feed, ["did"] = record["did"]!.DeepClone(), ["displayName"] = record["displayName"]!.DeepClone(),
                            ["description"] = record["description"]?.DeepClone(), ["acceptsInteractions"] = record["acceptsInteractions"]?.DeepClone(),
                        },
                        ["isOnline"] = true, ["isValid"] = true,
                    });
            case "app.bsky.feed.getAuthorFeed":
                return Json(new JsonObject { ["feed"] = BlueskyFeed.DeepClone() });
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static Dictionary<string, string> Form(string body)
    {
        var parsed = HttpUtility.ParseQueryString(body);
        return parsed.AllKeys.ToDictionary(k => k!, k => parsed[k]!);
    }

    private static HttpResponseMessage MetaError(int code, string message, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["code"] = code, ["error_subcode"] = 0 } }, status);

    private HttpResponseMessage FacebookGraph(HttpRequestMessage request, Uri uri, string body)
    {
        var path = uri.AbsolutePath["/v24.0/".Length..];
        var token = request.Headers.Authorization?.Parameter;
        if (path == "1434627783059383" && request.Method == HttpMethod.Get)
        {
            return token == "made-up-system-user-token"
                ? Json(new JsonObject { ["access_token"] = "made-up-page-token", ["id"] = path })
                : MetaError(190, "Invalid OAuth access token.", HttpStatusCode.Unauthorized);
        }
        if (token != "made-up-page-token")
        {
            return MetaError(190, "Invalid OAuth access token.", HttpStatusCode.Unauthorized);
        }
        switch (path)
        {
            case "1434627783059383/feed":
                FacebookPosts.Add(Form(body));
                return Json(new JsonObject { ["id"] = $"1434627783059383_{++ids}" });
            case "1434627783059383/photos":
                FacebookPhotos.Add(Form(body));
                return Json(new JsonObject { ["id"] = $"photo{++ids}", ["post_id"] = $"1434627783059383_{ids}" });
            case "1434627783059383/posts":
                return Json(new JsonObject { ["data"] = FacebookFeed.DeepClone() });
            default:
                return Json(new JsonObject { ["permalink_url"] = $"https://www.facebook.com/projecteuthyna/posts/{path}" });
        }
    }

    private HttpResponseMessage ThreadsGraph(HttpRequestMessage request, Uri uri, string body)
    {
        if (uri.AbsolutePath == "/refresh_access_token")
        {
            ThreadsRefreshes++;
            return Json(new JsonObject { ["access_token"] = $"made-up-threads-token-{ThreadsRefreshes + 1}", ["expires_in"] = 5184000 });
        }
        var token = request.Headers.Authorization?.Parameter;
        if (token is null || !token.StartsWith("made-up-threads-token", StringComparison.Ordinal))
        {
            return MetaError(190, "Invalid OAuth access token.", HttpStatusCode.Unauthorized);
        }
        var path = uri.AbsolutePath["/v1.0/".Length..];
        switch (path)
        {
            case "me/threads" when request.Method == HttpMethod.Post:
                ThreadsContainers.Add(Form(body));
                return Json(new JsonObject { ["id"] = $"container{ThreadsContainers.Count}" });
            case "me/threads":
                return Json(new JsonObject { ["data"] = ThreadsOwn.DeepClone() });
            case "me/threads_publish":
                ThreadsPublished.Add(Form(body)["creation_id"]);
                return Json(new JsonObject { ["id"] = $"thread{ThreadsPublished.Count}" });
            default:
                return Json(new JsonObject { ["permalink"] = $"https://www.threads.com/@projecteuthyna/post/{path}" });
        }
    }
}
