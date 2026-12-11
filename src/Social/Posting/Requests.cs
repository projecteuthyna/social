using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Social.Posting;

/// <summary>What an agent asks to have posted, as it gave it.</summary>
public sealed record PostDraft(
    string Account, string? Text, string? Link, IReadOnlyList<ImageRef>? Images, string? ReplyTo, string? Quote);

/// <summary>An image made with make_image, at the version that was looked at.</summary>
public sealed record ImageRef([property: JsonRequired] Guid Image, [property: JsonRequired] string Version);

/// <summary>What a post is about, so our_posts can answer "what have we said about this?".</summary>
public sealed record PostAbout(
    string? Story = null, string? Jurisdiction = null, string? Bill = null, string? Vote = null, string? Member = null);

/// <summary>
/// Another post that ours answers, quotes, reposts or likes, or an account we
/// follow. <see cref="Ref"/> is the platform's own handle on it.
/// </summary>
public sealed record TargetPost(string Url, string Author, string Text, bool Ours, JsonObject Ref);

public sealed record PreparedImage(
    Guid Image, string Version, string Url, string Sha256, string Alt, int Width, int Height, int Bytes);

/// <summary>A post checked and ready to send: everything the sender needs, with nothing left to look up but the page's card.</summary>
public sealed record Prepared(
    string Text, string? Link, IReadOnlyList<PreparedImage> Images, TargetPost? ReplyTo, TargetPost? Quote,
    string? Topic, IReadOnlyDictionary<string, string> Mentions, TargetPost? Subject = null);

/// <summary>A request to act on one of our accounts, and what became of it.</summary>
public sealed record PostRequest
{
    public const string Waiting = "waiting";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string Failed = "failed";
    public const string Lapsed = "lapsed";
    public const string Withdrawn = "withdrawn";

    public required Guid Id { get; init; }

    public required string Account { get; init; }
    public const string Post = "post";
    public const string Repost = "repost";
    public const string Like = "like";
    public const string Follow = "follow";

    /// <summary>What is asked for: a post, or a repost, like or follow of <see cref="Prepared.Subject"/>.</summary>
    public string Kind { get; init; } = Post;

    /// <summary>Aimed at another account: a reply to, quote of or mention of someone else. Paced.</summary>
    public required bool Outreach { get; init; }
    public required string State { get; init; }
    public required string Fingerprint { get; init; }
    public required PostDraft Draft { get; init; }
    public required Prepared Prepared { get; init; }
    public PostAbout? About { get; init; }

    /// <summary>A request of ours this one answers, which has to be sent first.</summary>
    public Guid? DependsOn { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LapsesAt { get; init; }

    /// <summary>After a platform that didn't answer: when to try again.</summary>
    public DateTimeOffset? NotBefore { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset? SendingAt { get; init; }
    public DateTimeOffset? DoneAt { get; init; }
    public string? Url { get; init; }

    /// <summary>The platform's handle on the post that was made, for a later reply to it.</summary>
    public JsonObject? SentRef { get; init; }
    public string? Failure { get; init; }

    /// <summary>The failure is that we can't tell whether it went out.</summary>
    public bool MayHaveGoneOut { get; init; }

    [JsonIgnore]
    public bool Open => State is Waiting or Sending;
}

/// <summary>Something wrong with a post that the agent can put right. Nothing was sent.</summary>
public sealed class CheckProblem(string message) : Exception(message);

/// <summary>The platform said no, and asking again the same way won't change that.</summary>
public sealed class PlatformRefused(string message) : Exception(message);

/// <summary>Our credential didn't work, or couldn't be read.</summary>
public sealed class SignInFailed(string message) : Exception(message);

/// <summary>The platform didn't answer, or asked us to slow down. Nothing was posted; trying later is right.</summary>
public sealed class PlatformBusy(string message) : Exception(message);

/// <summary>The call that posts was cut off, so the post may or may not exist. Never retried.</summary>
public sealed class OutcomeUnknown(string message) : Exception(message);
