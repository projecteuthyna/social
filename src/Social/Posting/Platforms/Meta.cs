using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Social.Commissioning;

namespace Social.Posting.Platforms;

/// <summary>What Facebook's and Threads' APIs share: form posts, a bearer token, and Meta's error shape.</summary>
internal static class MetaGraph
{
    public static async Task<PlatformHttp.Answer> CallAsync(
        HttpClient http, HttpMethod method, Uri url, string token, IEnumerable<KeyValuePair<string, string?>>? form,
        string platform, bool publishes, CancellationToken cancellationToken)
    {
        var fields = (form ?? []).Where(f => f.Value is not null).Select(f => new KeyValuePair<string, string>(f.Key, f.Value!)).ToList();
        if (method == HttpMethod.Get && fields.Count > 0)
        {
            url = new Uri(url + (url.Query.Length == 0 ? "?" : "&") + string.Join('&', fields.Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}")));
        }
        var request = new HttpRequestMessage(method, url);
        if (method != HttpMethod.Get)
        {
            request.Content = new FormUrlEncodedContent(fields);
        }
        // The token travels in the header, never in the URL, so it isn't in an error's text either.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var answer = await PlatformHttp.SendAsync(http, request, platform, publishes, cancellationToken);
        if (answer.Ok)
        {
            return answer;
        }
        throw Refusal(answer, platform);
    }

    public static Exception Refusal(PlatformHttp.Answer answer, string platform)
    {
        var error = answer.Body?["error"];
        var code = error.Number("code");
        var said = error.Text("message") ?? $"it answered {(int)answer.Status}";
        var facts = $"[code: {code.ToString(CultureInfo.InvariantCulture)}, subcode: {error.Number("error_subcode").ToString(CultureInfo.InvariantCulture)}]";
        if (code == 190 || answer.Status == HttpStatusCode.Unauthorized)
        {
            return new SignInFailed(
                $"{platform} no longer accepts our token. Someone has to generate a new one and store it in the key vault. {facts}");
        }
        if ((int)answer.Status is 429 or >= 500 || code is 1 or 2 or 4 or 17 or 32 or 613)
        {
            return new PlatformBusy($"{platform} answered {(int)answer.Status}. {facts}");
        }
        return new PlatformRefused($"{platform} refused it: {said} {facts}");
    }

    public static string? LastPathPart(string url, string after)
    {
        var at = url.IndexOf(after, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }
        var rest = url[(at + after.Length)..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        return end < 0 ? rest : rest[..end];
    }
}

/// <summary>
/// Our Facebook Page. The stored token is a system user's; each run exchanges
/// it for a Page token, and posts with that. Facebook builds a link's card
/// itself from the page it points to.
/// </summary>
public sealed class Facebook(
    IHttpClientFactory clients, ISecretStore secrets, IOptions<PostingOptions> options, IOptions<RecordOptions> record) : IPlatform
{
    public const string HttpClient = "facebook";
    private const string Via = "facebook";

    public string Name => "facebook";

    public PlatformRules Rules { get; } = new(
        63_206, 1,
        [PlatformRules.Link, PlatformRules.Images],
        [
            "A link shows as a card Facebook builds from the page it points to.",
            "A post takes a link or one image, not both.",
            "Replies and quotes on Facebook aren't built yet.",
        ]);

    private IReadOnlyCollection<string> OurHosts => [record.Value.SiteBaseUrl.Host, "www." + record.Value.SiteBaseUrl.Host];
    private Uri Graph => options.Value.FacebookGraph;

    public Task<TargetPost> FindPostAsync(Account account, string url, CancellationToken cancellationToken) =>
        throw new CheckProblem("Replies and quotes on Facebook aren't built yet.");

    public Task<PlatformCheck> CheckAsync(CheckInput input, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var length = input.Text.Length;
        if (length > Rules.MaxLength)
        {
            problems.Add($"The text is {length} characters and Facebook takes {Rules.MaxLength}.");
        }
        if (input.Link is not null && input.Card is null)
        {
            warnings.Add($"{input.CardProblem} Facebook builds the card itself, and may show a bare link.");
        }
        return Task.FromResult(new PlatformCheck(
            input.Text, length, input.Link is null ? null : PostText.Tagged(input.Link, Via, OurHosts),
            [], [], null, Outreach: false, problems, warnings, new Dictionary<string, string>()));
    }

    public async Task<SentPost> SendAsync(Account account, Prepared post, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(HttpClient);
        var token = await PageTokenAsync(account, http, cancellationToken);
        string? id;
        if (post.Images.Count > 0)
        {
            var image = post.Images[0];
            var photo = await MetaGraph.CallAsync(
                http, HttpMethod.Post, new Uri(Graph, $"{account.Id}/photos"), token,
                [new("url", image.Url), new("caption", post.Text), new("alt_text_custom", image.Alt)],
                "Facebook", publishes: true, cancellationToken);
            id = photo.Body.Text("post_id") ?? photo.Body.Text("id");
        }
        else
        {
            var made = await MetaGraph.CallAsync(
                http, HttpMethod.Post, new Uri(Graph, $"{account.Id}/feed"), token,
                [new("message", post.Text), new("link", post.Link)],
                "Facebook", publishes: true, cancellationToken);
            id = made.Body.Text("id");
        }
        if (id is null)
        {
            throw new OutcomeUnknown("Facebook answered without the post's id, so it may or may not have gone out.");
        }
        // The post exists now. Whatever happens reading its address, it is not posted again.
        var url = $"https://www.facebook.com/{id}";
        try
        {
            var read = await MetaGraph.CallAsync(
                http, HttpMethod.Get, new Uri(Graph, id), token, [new("fields", "permalink_url")],
                "Facebook", publishes: false, cancellationToken);
            url = read.Body.Text("permalink_url") ?? url;
        }
        catch (Exception e) when (e is PlatformBusy or PlatformRefused or SignInFailed)
        {
        }
        return new SentPost(url, new JsonObject { ["id"] = id });
    }

    public async Task<IReadOnlyList<OurPost>> RecentAsync(Account account, int limit, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(HttpClient);
        var token = await PageTokenAsync(account, http, cancellationToken);
        var answer = await MetaGraph.CallAsync(
            http, HttpMethod.Get, new Uri(Graph, $"{account.Id}/posts"), token,
            [new("limit", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture)),
             new("fields", "id,created_time,message,permalink_url,attachments{url}")],
            "Facebook", publishes: false, cancellationToken);
        var posts = new List<OurPost>();
        foreach (var post in answer.Body?["data"]?.AsArray() ?? [])
        {
            var link = post?["attachments"]?["data"]?.AsArray().FirstOrDefault().Text("url");
            // Facebook wraps an outbound link in its own redirect; show where it goes.
            if (link is not null && Uri.TryCreate(link, UriKind.Absolute, out var wrapped)
                && System.Web.HttpUtility.ParseQueryString(wrapped.Query)["u"] is { Length: > 0 } target)
            {
                link = target;
            }
            posts.Add(new OurPost(
                account.Name, post.Text("permalink_url") ?? $"https://www.facebook.com/{post.Text("id")}",
                DateTimeOffset.TryParse(post.Text("created_time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
                post.Text("message") ?? "", link, null, null));
        }
        return posts;
    }

    private async Task<string> PageTokenAsync(Account account, HttpClient http, CancellationToken cancellationToken)
    {
        var stored = await secrets.GetAsync(account.Secret, cancellationToken);
        var answer = await MetaGraph.CallAsync(
            http, HttpMethod.Get, new Uri(Graph, account.Id), stored.Value, [new("fields", "access_token")],
            "Facebook", publishes: false, cancellationToken);
        return answer.Body.Text("access_token")
            ?? throw new SignInFailed("Our Facebook token can't act as the Page. Someone has to check what it is assigned to.");
    }
}

/// <summary>
/// Our Threads profile. Its token lives 60 days and dies if it isn't
/// refreshed, so it is read from the vault for every post, refreshed once it
/// is a day old, and the new one stored back. A post is made in two calls:
/// create it, then publish it.
/// </summary>
public sealed partial class Threads(
    IHttpClientFactory clients, ISecretStore secrets, IOptions<PostingOptions> options, IOptions<RecordOptions> record,
    TimeProvider time) : IPlatform
{
    public const string HttpClient = "threads";
    private const string Via = "threads";

    [GeneratedRegex(@"(?:(?<=\s)|^)#([^\s#.&]{1,50})(?=\s|$)")]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?:(?<=\s)|^)@([A-Za-z0-9._]+)")]
    private static partial Regex Mention();

    private readonly SemaphoreSlim refreshing = new(1, 1);

    public string Name => "threads";

    public PlatformRules Rules { get; } = new(
        500, 1,
        [PlatformRules.Link, PlatformRules.Images, PlatformRules.Reply],
        [
            "A link shows as a card Threads builds from the page it points to. A reply or a post with an image shows no card.",
            "A post takes a link or one image, not both.",
            "The first #hashtag becomes the post's topic tag and leaves the text: Threads allows one, and shows it beside our name.",
            "A reply goes under one of our own posts. Replies under other accounts' posts, and quotes, aren't built yet.",
        ]);

    private IReadOnlyCollection<string> OurHosts => [record.Value.SiteBaseUrl.Host, "www." + record.Value.SiteBaseUrl.Host];
    private Uri Graph => options.Value.ThreadsGraph;

    public async Task<TargetPost> FindPostAsync(Account account, string url, CancellationToken cancellationToken)
    {
        var code = MetaGraph.LastPathPart(url, "/post/")
            ?? throw new CheckProblem(
                $"A Threads post is named by its URL, like https://www.threads.com/@{account.Handle}/post/CODE, and \"{url}\" isn't one.");
        PlatformHttp.Answer answer;
        try
        {
            var http = clients.CreateClient(HttpClient);
            answer = await MetaGraph.CallAsync(
                http, HttpMethod.Get, new Uri(Graph, "me/threads"), await TokenAsync(account, http, cancellationToken),
                [new("limit", "100"), new("fields", "id,permalink,text")], "Threads", publishes: false, cancellationToken);
        }
        catch (Exception e) when (e is PlatformBusy or PlatformRefused or SignInFailed)
        {
            throw new CheckProblem($"Our Threads posts couldn't be read to find the one to answer. {e.Message}");
        }
        foreach (var post in answer.Body?["data"]?.AsArray() ?? [])
        {
            if (post.Text("permalink") is { } permalink && MetaGraph.LastPathPart(permalink, "/post/") == code)
            {
                return new TargetPost(
                    url.Trim(), "@" + account.Handle, PostText.Excerpt(post.Text("text")), true,
                    new JsonObject { ["id"] = post.Text("id") });
            }
        }
        throw new CheckProblem(
            $"{url} is not among our last 100 Threads posts. On Threads a reply goes under one of our own posts; " +
            "replies under other accounts' posts aren't built yet.");
    }

    public Task<PlatformCheck> CheckAsync(CheckInput input, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var (text, topic) = SplitTopic(input.Text);
        if (text.Length == 0 && input.Text.Length > 0)
        {
            problems.Add("The post has no text besides its topic tag.");
        }
        var length = PostText.Length(text);
        if (length > Rules.MaxLength)
        {
            problems.Add($"The text is {length} characters and Threads takes {Rules.MaxLength}. Shorten it by {length - Rules.MaxLength}.");
        }
        string? link = null;
        if (input.Link is not null)
        {
            link = PostText.Tagged(input.Link, Via, OurHosts);
            if (input.ReplyTo is not null)
            {
                problems.Add("A Threads reply shows no card. Put the URL in the text and leave link out.");
            }
            else if (input.Card is null)
            {
                warnings.Add($"{input.CardProblem} Threads builds the card itself, and may show a bare link.");
            }
        }
        var mentions = Mention().Matches(text).Select(m => m.Groups[1].Value.TrimEnd('.'))
            .Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var others = mentions.Where(m => !string.Equals(m, input.Account.Handle, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
        {
            warnings.Add("Threads makes a mention of an @username as typed, and the service can't check that the account exists.");
        }
        return Task.FromResult(new PlatformCheck(
            text, length, link, [.. mentions.Select(m => new MentionSeen("@" + m, true))],
            topic is null ? [] : ["#" + topic], topic, Outreach: others.Count > 0 || input.ReplyTo is { Ours: false },
            problems, warnings, new Dictionary<string, string>()));
    }

    /// <summary>The text and its topic tag: the first hashtag, without its #, taken out of the text.</summary>
    public static (string Text, string? Topic) SplitTopic(string text)
    {
        var match = Tag().Match(text);
        if (!match.Success)
        {
            return (text, null);
        }
        var before = text[..match.Index];
        var after = text[(match.Index + match.Length)..];
        if (before.EndsWith(' ') || before.EndsWith('\t'))
        {
            after = after.TrimStart(' ', '\t');
        }
        return ((before + after).Trim(), match.Groups[1].Value);
    }

    public async Task<SentPost> SendAsync(Account account, Prepared post, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(HttpClient);
        var token = await TokenAsync(account, http, cancellationToken);
        var image = post.Images.Count > 0 ? post.Images[0] : null;
        var container = await MetaGraph.CallAsync(
            http, HttpMethod.Post, new Uri(Graph, "me/threads"), token,
            [
                new("media_type", image is null ? "TEXT" : "IMAGE"),
                new("text", post.Text),
                new("image_url", image?.Url),
                new("alt_text", image?.Alt),
                new("link_attachment", image is null && post.ReplyTo is null ? post.Link : null),
                new("topic_tag", post.Topic),
                new("reply_to_id", post.ReplyTo?.Ref.Text("id")),
            ],
            "Threads", publishes: false, cancellationToken);
        var creation = container.Body.Text("id") ?? throw new PlatformBusy("Threads made no container for the post.");

        // Publishing can run ahead of the container, most of all with an image.
        string? id = null;
        for (var attempt = 0; id is null; attempt++)
        {
            try
            {
                var published = await MetaGraph.CallAsync(
                    http, HttpMethod.Post, new Uri(Graph, "me/threads_publish"), token, [new("creation_id", creation)],
                    "Threads", publishes: true, cancellationToken);
                id = published.Body.Text("id")
                    ?? throw new OutcomeUnknown("Threads answered without the post's id, so it may or may not have gone out.");
            }
            catch (PlatformRefused) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), time, cancellationToken);
            }
        }

        var url = $"https://www.threads.com/@{account.Handle}";
        try
        {
            var read = await MetaGraph.CallAsync(
                http, HttpMethod.Get, new Uri(Graph, id), token, [new("fields", "permalink")],
                "Threads", publishes: false, cancellationToken);
            url = read.Body.Text("permalink") ?? url;
        }
        catch (Exception e) when (e is PlatformBusy or PlatformRefused or SignInFailed)
        {
        }
        return new SentPost(url, new JsonObject { ["id"] = id });
    }

    public async Task<IReadOnlyList<OurPost>> RecentAsync(Account account, int limit, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(HttpClient);
        var answer = await MetaGraph.CallAsync(
            http, HttpMethod.Get, new Uri(Graph, "me/threads"), await TokenAsync(account, http, cancellationToken),
            [new("limit", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture)),
             new("fields", "id,timestamp,text,permalink,media_type,link_attachment_url")],
            "Threads", publishes: false, cancellationToken);
        var posts = new List<OurPost>();
        foreach (var post in answer.Body?["data"]?.AsArray() ?? [])
        {
            posts.Add(new OurPost(
                account.Name, post.Text("permalink") ?? "",
                DateTimeOffset.TryParse(post.Text("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
                post.Text("text") ?? "", post.Text("link_attachment_url"), null, null));
        }
        return posts;
    }

    /// <summary>The token as the vault has it now, refreshed and stored back first when it is a day old.</summary>
    private async Task<string> TokenAsync(Account account, HttpClient http, CancellationToken cancellationToken)
    {
        await refreshing.WaitAsync(cancellationToken);
        try
        {
            var stored = await secrets.GetAsync(account.Secret, cancellationToken);
            if (time.GetUtcNow() - stored.StoredAt < options.Value.ThreadsRefreshAfter)
            {
                return stored.Value;
            }
            // The refresh call takes the token as a parameter. Its URL is never logged or put in an error.
            var url = new Uri($"{options.Value.ThreadsRefresh}?grant_type=th_refresh_token&access_token={Uri.EscapeDataString(stored.Value)}");
            PlatformHttp.Answer answer;
            try
            {
                answer = await PlatformHttp.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, url), "Threads", publishes: false, cancellationToken);
            }
            catch (PlatformBusy)
            {
                // The token we have still works until it expires; refreshing can wait for the next post.
                return stored.Value;
            }
            if (!answer.Ok || answer.Body.Text("access_token") is not { } fresh)
            {
                if (answer.Body?["error"].Number("code") == 190)
                {
                    throw new SignInFailed(
                        "Our Threads token has expired and can't be refreshed. Someone has to generate a new one and store it in the key vault.");
                }
                return stored.Value;
            }
            await secrets.SetAsync(account.Secret, fresh, cancellationToken);
            return fresh;
        }
        finally
        {
            refreshing.Release();
        }
    }
}
