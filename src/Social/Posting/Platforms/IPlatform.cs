using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Social.Posting.Platforms;

/// <summary>What a platform allows in a post, as our_accounts tells an agent.</summary>
public sealed record PlatformRules(int MaxLength, int MaxImages, IReadOnlyList<string> Can, IReadOnlyList<string> Notes)
{
    public const string Link = "link";
    public const string Images = "images";
    public const string Reply = "reply";
    public const string Quote = "quote";
    public const string Repost = "repost";
    public const string Like = "like";
    public const string Follow = "follow";
}

public sealed record MentionSeen(string Handle, bool Known);

/// <summary>What a platform makes of a post's text, before anything is sent.</summary>
public sealed record PlatformCheck(
    string Text, int Length, string? Link, IReadOnlyList<MentionSeen> Mentions, IReadOnlyList<string> Tags,
    string? Topic, bool Outreach, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string> MentionIds);

/// <summary>What the common checks found, handed to the platform for its own.</summary>
public sealed record CheckInput(
    Account Account, string Text, string? Link, IReadOnlyList<PreparedImage> Images, TargetPost? ReplyTo,
    TargetPost? Quote, LinkCard? Card, string? CardProblem);

public sealed record SentPost(string Url, JsonObject Ref);

/// <summary>One of our posts as its platform shows it.</summary>
public sealed record OurPost(
    string Account, string Url, DateTimeOffset? PostedAt, string Text, string? Link, string? ReplyTo,
    PostCounts? Counts);

public sealed record PostCounts(int Likes, int Replies, int Reposts, int Quotes);

/// <summary>
/// A social platform, as the service uses it. Checking sends nothing and
/// uses no credential where the platform has public reads.
/// </summary>
public interface IPlatform
{
    string Name { get; }
    PlatformRules Rules { get; }

    /// <summary>The post at a URL, to answer or quote. A <see cref="CheckProblem"/> when it can't be used.</summary>
    Task<TargetPost> FindPostAsync(Account account, string url, CancellationToken cancellationToken);

    Task<PlatformCheck> CheckAsync(CheckInput input, CancellationToken cancellationToken);

    /// <summary>
    /// Posts. Everything before the one call that publishes may be retried
    /// (<see cref="PlatformBusy"/>); if that call is cut off, the outcome is
    /// unknown (<see cref="OutcomeUnknown"/>) and nothing is retried.
    /// </summary>
    Task<SentPost> SendAsync(Account account, Prepared post, CancellationToken cancellationToken);

    /// <summary>An account to follow, by its handle or profile URL. A <see cref="CheckProblem"/> when there is none.</summary>
    Task<TargetPost> FindAccountAsync(Account account, string who, CancellationToken cancellationToken) =>
        throw new CheckProblem($"Following isn't something the service can do on {Name} yet.");

    /// <summary>
    /// Reposts or likes a post, or follows an account. Doing what is already
    /// done changes nothing and succeeds. Failures are sorted as for
    /// <see cref="SendAsync"/>.
    /// </summary>
    Task<SentPost> ActAsync(Account account, string kind, TargetPost subject, CancellationToken cancellationToken) =>
        throw new PlatformRefused($"A {kind} isn't something the service can do on {Name} yet.");

    /// <summary>Our most recent posts on the account, newest first.</summary>
    Task<IReadOnlyList<OurPost>> RecentAsync(Account account, int limit, CancellationToken cancellationToken);
}

/// <summary>One HTTP call to a platform, with its failures sorted into the kinds the sender acts on.</summary>
public static class PlatformHttp
{
    public sealed record Answer(HttpStatusCode Status, JsonNode? Body)
    {
        public bool Ok => (int)Status is >= 200 and < 300;
    }

    /// <param name="publishes">This is the call that makes the post: cut off, its outcome is unknown.</param>
    public static async Task<Answer> SendAsync(
        HttpClient http, HttpRequestMessage request, string platform, bool publishes, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? body = null;
            try
            {
                body = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
            }
            return new Answer(response.StatusCode, body);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            if (publishes)
            {
                throw new OutcomeUnknown(
                    $"{platform} was cut off while the post was being made, so it may or may not have gone out.");
            }
            throw new PlatformBusy($"{platform} didn't answer.");
        }
    }

    public static string? Text(this JsonNode? node, params string[] path)
    {
        foreach (var name in path)
        {
            node = node is JsonObject o ? o[name] : null;
        }
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : node?.ToString();
    }

    public static int Number(this JsonNode? node, string name) =>
        node is JsonObject o && o[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
}
