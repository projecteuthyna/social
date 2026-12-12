using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Social.Commissioning;

namespace Social.Posting.Platforms;

/// <summary>
/// Bluesky. Public reads go to the AppView with no session; posting opens a
/// session with the account's app password and keeps it for the process.
/// Bluesky builds nothing from a post's text: the links, tags, mentions and
/// the link's card are all made here.
/// </summary>
public sealed partial class Bluesky(
    IHttpClientFactory clients, ISecretStore secrets, ILinkCards cards,
    IOptions<PostingOptions> options, IOptions<RecordOptions> record, TimeProvider time) : IPlatform
{
    public const string HttpClient = "bluesky";
    private const string Via = "bsky";
    private const int MaxBlob = 1_000_000;

    // The characters the Bluesky app ends a hashtag at, as it does at whitespace.
    [GeneratedRegex(@"(?<!\S)[#＃]([^\s­⁠ ​‌‍⃢]+)")]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?:^|(?<=[\s(]))@([a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)+)")]
    private static partial Regex Mention();

    [GeneratedRegex(@"^https://bsky\.app/profile/([^/]+)/post/([a-z0-9]+)/?$")]
    private static partial Regex PostUrl();

    private readonly SemaphoreSlim signIn = new(1, 1);
    private Session? session;

    private sealed record Session(string Did, string AccessJwt, string RefreshJwt);

    public string Name => "bluesky";

    public PlatformRules Rules { get; } = new(
        300, 4,
        [
            PlatformRules.Link, PlatformRules.Images, PlatformRules.Reply, PlatformRules.Quote,
            PlatformRules.Repost, PlatformRules.Like, PlatformRules.Follow,
        ],
        [
            "A link shows as a card built from the page it points to.",
            "A post takes a link or images, not both. A URL written in the text is still a link, without a card.",
            "A mention is written @handle with its domain, like @example.bsky.social, and has to be a real handle.",
            "Replies to, quotes of and mentions of other accounts, and follows, are sent five minutes apart.",
        ]);

    private IReadOnlyCollection<string> OurHosts => [record.Value.SiteBaseUrl.Host, "www." + record.Value.SiteBaseUrl.Host];

    public async Task<TargetPost> FindPostAsync(Account account, string url, CancellationToken cancellationToken)
    {
        var match = PostUrl().Match(url.Trim());
        if (!match.Success)
        {
            throw new CheckProblem(
                $"A Bluesky post is named by its URL, like https://bsky.app/profile/handle/post/3abc, and \"{url}\" isn't one.");
        }
        var actor = match.Groups[1].Value;
        var did = actor.StartsWith("did:", StringComparison.Ordinal) ? actor : await ResolveAsync(actor, cancellationToken);
        if (did is null)
        {
            throw new CheckProblem($"Bluesky knows no account @{actor}, so there is no post at {url}.");
        }
        var uri = $"at://{did}/app.bsky.feed.post/{match.Groups[2].Value}";
        var answer = await AppViewAsync($"app.bsky.feed.getPosts?uris={Uri.EscapeDataString(uri)}", cancellationToken);
        if (answer.Body?["posts"] is not JsonArray { Count: > 0 } posts)
        {
            throw new CheckProblem($"There is no post at {url}: it was deleted, or the account blocks us.");
        }
        var post = posts[0]!;
        var parent = new JsonObject { ["uri"] = post.Text("uri"), ["cid"] = post.Text("cid") };
        var root = post["record"]?["reply"]?["root"]?.DeepClone() ?? parent.DeepClone();
        return new TargetPost(
            url.Trim(), "@" + post.Text("author", "handle"), PostText.Excerpt(post.Text("record", "text")),
            post.Text("author", "did") == account.Id,
            new JsonObject { ["uri"] = parent["uri"]!.DeepClone(), ["cid"] = parent["cid"]!.DeepClone(), ["root"] = root });
    }

    public async Task<PlatformCheck> CheckAsync(CheckInput input, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var text = input.Text;
        var length = PostText.Length(text);
        if (length > Rules.MaxLength)
        {
            problems.Add($"The text is {length} characters and Bluesky takes {Rules.MaxLength}. Shorten it by {length - Rules.MaxLength}.");
        }

        var seen = new List<MentionSeen>();
        var ids = new Dictionary<string, string>();
        foreach (var handle in Mention().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var did = await ResolveAsync(handle, cancellationToken);
            seen.Add(new MentionSeen("@" + handle, did is not null));
            if (did is null)
            {
                problems.Add($"@{handle} is not a Bluesky handle. Fix it, or take the @ off so it reads as plain text.");
            }
            else
            {
                ids[handle.ToLowerInvariant()] = did;
            }
        }

        string? link = null;
        if (input.Link is not null)
        {
            link = PostText.Tagged(input.Link, Via, OurHosts);
            if (input.Card is null)
            {
                problems.Add(
                    $"{input.CardProblem} Bluesky shows a link only as a card built from the page. To post without " +
                    "a card, put the URL in the text and leave link out.");
            }
            else if (input.Card.Image is { } picture)
            {
                try
                {
                    var (bytes, _) = await cards.FetchAsync(picture, cancellationToken);
                    if (bytes.Length > MaxBlob)
                    {
                        problems.Add(
                            $"The card's picture is {bytes.Length:N0} bytes and Bluesky takes up to {MaxBlob:N0}. The page needs a smaller one.");
                    }
                }
                catch (PlatformBusy e)
                {
                    warnings.Add($"{e.Message} If it still doesn't when the post is sent, the post waits and is tried again.");
                }
            }
        }
        foreach (var image in input.Images.Where(i => i.Bytes > MaxBlob))
        {
            problems.Add($"Image {image.Image} is {image.Bytes:N0} bytes and Bluesky takes up to {MaxBlob:N0}.");
        }

        var outreach = input.ReplyTo is { Ours: false } || input.Quote is { Ours: false } || ids.Values.Any(d => d != input.Account.Id);
        return new PlatformCheck(
            text, length, link, seen, [.. Tags(text).Select(t => "#" + t.Tag)], null, outreach, problems, warnings, ids);
    }

    public async Task<SentPost> SendAsync(Account account, Prepared post, CancellationToken cancellationToken)
    {
        var record = new JsonObject
        {
            ["$type"] = "app.bsky.feed.post",
            ["text"] = post.Text,
            ["langs"] = new JsonArray("en"),
            ["createdAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
        if (Facets(post) is { Count: > 0 } facets)
        {
            record["facets"] = facets;
        }
        JsonObject? root = null;
        if (post.ReplyTo is { } parent)
        {
            root = parent.Ref["root"]!.AsObject();
            record["reply"] = new JsonObject
            {
                ["root"] = root.DeepClone(),
                ["parent"] = new JsonObject { ["uri"] = parent.Ref["uri"]!.DeepClone(), ["cid"] = parent.Ref["cid"]!.DeepClone() },
            };
        }

        JsonObject? media = null;
        if (post.Link is not null)
        {
            LinkCard card;
            try
            {
                card = await cards.ReadAsync(post.Link, cancellationToken);
            }
            catch (CheckProblem e)
            {
                // The page had a card when the post was checked, so this is the page being away.
                throw new PlatformBusy(e.Message);
            }
            var external = new JsonObject { ["uri"] = post.Link, ["title"] = card.Title, ["description"] = card.Description };
            if (card.Image is { } picture)
            {
                var (bytes, type) = await cards.FetchAsync(picture, cancellationToken);
                if (bytes.Length > MaxBlob)
                {
                    throw new PlatformRefused($"The card's picture is {bytes.Length:N0} bytes and Bluesky takes up to {MaxBlob:N0}.");
                }
                external["thumb"] = await UploadAsync(account, bytes, type, cancellationToken);
            }
            media = new JsonObject { ["$type"] = "app.bsky.embed.external", ["external"] = external };
        }
        else if (post.Images.Count > 0)
        {
            var images = new JsonArray();
            foreach (var image in post.Images)
            {
                var (bytes, type) = await cards.FetchAsync(image.Url, cancellationToken);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), image.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PlatformRefused(
                        $"Image {image.Image} is not the file that was looked at: what is stored now doesn't match version {image.Version}.");
                }
                images.Add(new JsonObject
                {
                    ["image"] = await UploadAsync(account, bytes, type, cancellationToken),
                    ["alt"] = image.Alt,
                    ["aspectRatio"] = new JsonObject { ["width"] = image.Width, ["height"] = image.Height },
                });
            }
            media = new JsonObject { ["$type"] = "app.bsky.embed.images", ["images"] = images };
        }
        if (post.Quote is { } quoted)
        {
            var quote = new JsonObject
            {
                ["$type"] = "app.bsky.embed.record",
                ["record"] = new JsonObject { ["uri"] = quoted.Ref["uri"]!.DeepClone(), ["cid"] = quoted.Ref["cid"]!.DeepClone() },
            };
            record["embed"] = media is null
                ? quote
                : new JsonObject { ["$type"] = "app.bsky.embed.recordWithMedia", ["record"] = quote, ["media"] = media };
        }
        else if (media is not null)
        {
            record["embed"] = media;
        }

        var answer = await AuthorizedAsync(account, token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.repo.createRecord"))
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["repo"] = account.Id, ["collection"] = "app.bsky.feed.post", ["record"] = record.DeepClone(),
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, publishes: true, cancellationToken);
        var uri = answer.Body.Text("uri") ?? throw new OutcomeUnknown("Bluesky answered without the post's address, so it may or may not have gone out.");
        var made = new JsonObject { ["uri"] = uri, ["cid"] = answer.Body.Text("cid") };
        return new SentPost(
            $"https://bsky.app/profile/{account.Handle}/post/{uri[(uri.LastIndexOf('/') + 1)..]}",
            new JsonObject { ["uri"] = uri, ["cid"] = answer.Body.Text("cid"), ["root"] = root?.DeepClone() ?? made });
    }

    [GeneratedRegex(@"^(?:https://bsky\.app/profile/([^/?#]+)/?|@?([a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)+)|(did:[a-z]+:[a-zA-Z0-9._:%-]+))$")]
    private static partial Regex Who();

    public async Task<TargetPost> FindAccountAsync(Account account, string who, CancellationToken cancellationToken)
    {
        var match = Who().Match(who.Trim());
        if (!match.Success)
        {
            throw new CheckProblem(
                $"A Bluesky account is named by its handle, like @example.bsky.social, or its profile's URL, and \"{who}\" is neither.");
        }
        var actor = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
        var answer = await AppViewAsync(
            $"app.bsky.actor.getProfile?actor={Uri.EscapeDataString(actor)}", cancellationToken, missingIsAnAnswer: true);
        if (!answer.Ok || answer.Body.Text("did") is not { } did)
        {
            throw new CheckProblem($"Bluesky knows no account {(actor.StartsWith("did:", StringComparison.Ordinal) ? actor : "@" + actor)}.");
        }
        var handle = answer.Body.Text("handle") ?? actor;
        var name = answer.Body.Text("displayName");
        var says = PostText.Excerpt(answer.Body.Text("description"));
        return new TargetPost(
            $"https://bsky.app/profile/{handle}", "@" + handle,
            string.IsNullOrWhiteSpace(name) ? says : string.IsNullOrWhiteSpace(says) ? name : $"{name}: {says}",
            did == account.Id, new JsonObject { ["did"] = did });
    }

    public async Task<SentPost> ActAsync(Account account, string kind, TargetPost subject, CancellationToken cancellationToken)
    {
        var follow = kind == PostRequest.Follow;
        var (collection, seen) = kind switch
        {
            PostRequest.Repost => ("app.bsky.feed.repost", "repost"),
            PostRequest.Like => ("app.bsky.feed.like", "like"),
            PostRequest.Follow => ("app.bsky.graph.follow", "following"),
            _ => throw new PlatformRefused($"A {kind} isn't something the service can do on Bluesky."),
        };
        var target = follow ? subject.Ref.Text("did") : subject.Ref.Text("uri");
        if (target is null)
        {
            throw new PlatformRefused($"The service lost track of what to {kind}. Ask again.");
        }

        // Asked of Bluesky as us, the post or profile says whether we've done this already.
        // A second record would be a second like, so what is done is left as it is.
        try
        {
            var read = follow
                ? $"app.bsky.actor.getProfile?actor={Uri.EscapeDataString(target)}"
                : $"app.bsky.feed.getPosts?uris={Uri.EscapeDataString(target)}";
            var now = await AuthorizedAsync(account, token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.Value.BlueskyPds, read));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return request;
            }, publishes: false, cancellationToken);
            var viewer = follow ? now.Body?["viewer"] : (now.Body?["posts"] as JsonArray)?.FirstOrDefault()?["viewer"];
            if (!follow && now.Body?["posts"] is JsonArray { Count: 0 })
            {
                throw new CheckProblem($"There is no longer a post at {subject.Url}.");
            }
            if (viewer.Text(seen) is { } already)
            {
                return new SentPost(subject.Url, new JsonObject { ["uri"] = already });
            }
        }
        catch (PlatformRefused)
        {
            // Bluesky wouldn't say. Its answer to the act itself is the one that counts.
        }

        var record = new JsonObject
        {
            ["$type"] = collection,
            ["subject"] = follow ? target : new JsonObject { ["uri"] = target, ["cid"] = subject.Ref.Text("cid") },
            ["createdAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
        var answer = await AuthorizedAsync(account, token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.repo.createRecord"))
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["repo"] = account.Id, ["collection"] = collection, ["record"] = record.DeepClone(),
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, publishes: true, cancellationToken);
        return new SentPost(subject.Url, new JsonObject { ["uri"] = answer.Body.Text("uri") });
    }

    public async Task<IReadOnlyList<OurPost>> RecentAsync(Account account, int limit, CancellationToken cancellationToken)
    {
        var answer = await AppViewAsync(
            $"app.bsky.feed.getAuthorFeed?actor={Uri.EscapeDataString(account.Id)}&limit={Math.Clamp(limit, 1, 100)}&filter=posts_with_replies",
            cancellationToken);
        var posts = new List<OurPost>();
        foreach (var item in answer.Body?["feed"]?.AsArray() ?? [])
        {
            // A repost of someone else's post is in the feed, and isn't a post of ours.
            if (item?["reason"] is not null || item?["post"] is not { } post || post.Text("author", "did") != account.Id)
            {
                continue;
            }
            var uri = post.Text("uri") ?? "";
            var parent = post["record"]?["reply"]?["parent"].Text("uri");
            posts.Add(new OurPost(
                account.Name,
                $"https://bsky.app/profile/{account.Handle}/post/{uri[(uri.LastIndexOf('/') + 1)..]}",
                DateTimeOffset.TryParse(post.Text("record", "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
                post.Text("record", "text") ?? "",
                post["embed"]?["external"].Text("uri") ?? post["embed"]?["media"]?["external"].Text("uri"),
                parent is null ? null : WebUrl(parent),
                new PostCounts(post.Number("likeCount"), post.Number("replyCount"), post.Number("repostCount"), post.Number("quoteCount"))));
        }
        return posts;
    }

    private static string WebUrl(string atUri)
    {
        var parts = atUri["at://".Length..].Split('/');
        return parts.Length == 3 ? $"https://bsky.app/profile/{parts[0]}/post/{parts[2]}" : atUri;
    }

    /// <summary>Links, tags and mentions, placed by UTF-8 byte offset as Bluesky wants them.</summary>
    private JsonArray Facets(Prepared post)
    {
        var text = post.Text;
        var facets = new JsonArray();
        JsonObject Facet(int index, string shown, JsonObject feature) => new()
        {
            ["index"] = new JsonObject
            {
                ["byteStart"] = PostText.Utf8Length(text[..index]),
                ["byteEnd"] = PostText.Utf8Length(text[..index]) + PostText.Utf8Length(shown),
            },
            ["features"] = new JsonArray(feature),
        };
        foreach (var (index, url) in PostText.Urls(text))
        {
            facets.Add(Facet(index, url, new JsonObject
            {
                ["$type"] = "app.bsky.richtext.facet#link", ["uri"] = PostText.Tagged(url, Via, OurHosts),
            }));
        }
        foreach (var (index, tag) in Tags(text))
        {
            facets.Add(Facet(index, text.Substring(index, 1) + tag, new JsonObject
            {
                ["$type"] = "app.bsky.richtext.facet#tag", ["tag"] = tag,
            }));
        }
        foreach (Match mention in Mention().Matches(text))
        {
            if (post.Mentions.TryGetValue(mention.Groups[1].Value.ToLowerInvariant(), out var did))
            {
                var at = mention.Groups[1].Index - 1;
                facets.Add(Facet(at, "@" + mention.Groups[1].Value, new JsonObject
                {
                    ["$type"] = "app.bsky.richtext.facet#mention", ["did"] = did,
                }));
            }
        }
        return facets;
    }

    /// <summary>
    /// Hashtags by the Bluesky app's rules: after whitespace or at the start,
    /// trailing punctuation left out, not all digits, at most 64 characters,
    /// and never inside a URL.
    /// </summary>
    private static IEnumerable<(int Index, string Tag)> Tags(string text)
    {
        var urls = PostText.Urls(text).Select(u => (Start: u.Index, End: u.Index + u.Url.Length)).ToList();
        foreach (Match match in Tag().Matches(text))
        {
            var tag = match.Groups[1].Value;
            while (tag.Length > 0 && char.IsPunctuation(tag[^1]))
            {
                tag = tag[..^1];
            }
            if (tag.Length is 0 or > 64 || tag.All(c => char.IsDigit(c) || char.IsPunctuation(c))
                || urls.Any(u => u.Start <= match.Index && match.Index < u.End))
            {
                continue;
            }
            yield return (match.Index, tag);
        }
    }

    /// <summary>A public read from Bluesky, with no session. A 400 is an answer when <paramref name="missingIsAnAnswer"/>.</summary>
    public Task<PlatformHttp.Answer> ReadAsync(string call, CancellationToken cancellationToken, bool missingIsAnAnswer = false) =>
        AppViewAsync(call, cancellationToken, missingIsAnAnswer);

    /// <summary>Writes a record on our account at a key we choose, replacing what is there. Safe to repeat.</summary>
    public async Task PutRecordAsync(Account account, string collection, string rkey, JsonObject record, CancellationToken cancellationToken)
    {
        await AuthorizedAsync(account, token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.repo.putRecord"))
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["repo"] = account.Id, ["collection"] = collection, ["rkey"] = rkey, ["record"] = record.DeepClone(),
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, publishes: false, cancellationToken);
    }

    private async Task<string?> ResolveAsync(string handle, CancellationToken cancellationToken)
    {
        var answer = await AppViewAsync(
            $"com.atproto.identity.resolveHandle?handle={Uri.EscapeDataString(handle)}", cancellationToken, missingIsAnAnswer: true);
        return answer.Ok ? answer.Body.Text("did") : null;
    }

    private async Task<PlatformHttp.Answer> AppViewAsync(string call, CancellationToken cancellationToken, bool missingIsAnAnswer = false)
    {
        PlatformHttp.Answer answer;
        try
        {
            answer = await PlatformHttp.SendAsync(
                clients.CreateClient(HttpClient), new HttpRequestMessage(HttpMethod.Get, new Uri(options.Value.BlueskyAppView, call)),
                "Bluesky", publishes: false, cancellationToken);
        }
        catch (PlatformBusy e)
        {
            throw new CheckProblem($"{e.Message} Try again in a minute.");
        }
        if (answer.Ok || (missingIsAnAnswer && answer.Status == HttpStatusCode.BadRequest))
        {
            return answer;
        }
        throw new CheckProblem($"Bluesky answered {(int)answer.Status} to a read. Try again in a minute.");
    }

    private async Task<JsonNode> UploadAsync(Account account, byte[] bytes, string type, CancellationToken cancellationToken)
    {
        var answer = await AuthorizedAsync(account, token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.repo.uploadBlob"))
            {
                Content = new ByteArrayContent(bytes),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, publishes: false, cancellationToken);
        return answer.Body?["blob"]?.DeepClone() ?? throw new PlatformBusy("Bluesky took the picture and gave nothing back.");
    }

    /// <summary>A call with our session. An expired session is renewed once and the call made again.</summary>
    private async Task<PlatformHttp.Answer> AuthorizedAsync(
        Account account, Func<string, HttpRequestMessage> request, bool publishes, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var current = await SessionAsync(account, renew: attempt > 0, cancellationToken);
            var answer = await PlatformHttp.SendAsync(
                clients.CreateClient(HttpClient), request(current.AccessJwt), "Bluesky", publishes, cancellationToken);
            if (answer.Ok)
            {
                return answer;
            }
            var error = answer.Body.Text("error");
            if (attempt == 0 && (answer.Status == HttpStatusCode.Unauthorized || error is "ExpiredToken" or "InvalidToken"))
            {
                continue;
            }
            throw Refusal(answer);
        }
    }

    private async Task<Session> SessionAsync(Account account, bool renew, CancellationToken cancellationToken)
    {
        await signIn.WaitAsync(cancellationToken);
        try
        {
            if (session is not null && !renew)
            {
                return session;
            }
            var http = clients.CreateClient(HttpClient);
            if (session is { } old)
            {
                var refresh = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.server.refreshSession"));
                refresh.Headers.Authorization = new AuthenticationHeaderValue("Bearer", old.RefreshJwt);
                var refreshed = await PlatformHttp.SendAsync(http, refresh, "Bluesky", publishes: false, cancellationToken);
                if (refreshed.Ok && refreshed.Body.Text("accessJwt") is { } access)
                {
                    return session = new Session(old.Did, access, refreshed.Body.Text("refreshJwt") ?? old.RefreshJwt);
                }
                session = null;
            }
            var password = await secrets.GetAsync(account.Secret, cancellationToken);
            var create = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Value.BlueskyPds, "com.atproto.server.createSession"))
            {
                Content = JsonContent.Create(new JsonObject { ["identifier"] = account.Handle, ["password"] = password.Value }),
            };
            var created = await PlatformHttp.SendAsync(http, create, "Bluesky", publishes: false, cancellationToken);
            if (!created.Ok)
            {
                if (created.Status is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
                {
                    throw new SignInFailed(
                        "Bluesky didn't accept our app password. Someone has to make a new one for the account and store it in the key vault.");
                }
                throw Refusal(created);
            }
            return session = new Session(
                created.Body.Text("did") ?? account.Id, created.Body.Text("accessJwt") ?? "", created.Body.Text("refreshJwt") ?? "");
        }
        finally
        {
            signIn.Release();
        }
    }

    private static Exception Refusal(PlatformHttp.Answer answer)
    {
        var error = answer.Body.Text("error");
        var said = answer.Body.Text("message");
        if ((int)answer.Status is 429 or >= 500 || error is "RateLimitExceeded" or "UpstreamFailure")
        {
            return new PlatformBusy($"Bluesky answered {(int)answer.Status}{(error is null ? "" : $" ({error})")}.");
        }
        if (answer.Status == HttpStatusCode.Unauthorized || error is "AccountTakedown" or "AccountDeactivated" or "AuthenticationRequired")
        {
            return new SignInFailed($"Bluesky no longer accepts our sign-in{(error is null ? "" : $" ({error})")}.");
        }
        return new PlatformRefused($"Bluesky refused it: {said ?? error ?? ((int)answer.Status).ToString(CultureInfo.InvariantCulture)}. [code: {error ?? "none"}]");
    }
}
