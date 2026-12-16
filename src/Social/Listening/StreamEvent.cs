using System.Text.Json;

namespace Social.Listening;

/// <summary>
/// One event from Jetstream that the service acts on: a post or a repost,
/// made or deleted.
/// </summary>
/// <param name="Did">The account whose record it is.</param>
/// <param name="TimeUs">Jetstream's time for the event, in microseconds. It is also the cursor.</param>
/// <param name="ReplyParent">For a post that is a reply, the address of the post it answers.</param>
/// <param name="Subject">For a repost, the address of the post reposted.</param>
/// <param name="ForArchive">For a new post, whether the archive keeps it: it is tagged English, or has no language tag.</param>
public readonly record struct StreamEvent(
    string Did, long TimeUs, string Collection, string Operation, string Rkey, string? ReplyParent, string? Subject, bool ForArchive)
{
    public const string Post = "app.bsky.feed.post";
    public const string Repost = "app.bsky.feed.repost";
    public const string Create = "create";
    public const string Delete = "delete";

    /// <summary>The record's address.</summary>
    public string Uri => $"at://{Did}/{Collection}/{Rkey}";

    /// <summary>The account an address belongs to, or null when it isn't an address.</summary>
    public static string? DidOf(string? uri)
    {
        if (uri is null || !uri.StartsWith("at://", StringComparison.Ordinal))
        {
            return null;
        }
        var end = uri.IndexOf('/', 5);
        var did = end < 0 ? uri[5..] : uri[5..end];
        return did.StartsWith("did:", StringComparison.Ordinal) ? did : null;
    }

    /// <summary>Reads an event. False for anything the service doesn't act on, and for anything malformed.</summary>
    public static bool TryRead(ReadOnlyMemory<byte> json, out StreamEvent read)
    {
        read = default;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (Text(root, "kind") != "commit" || !root.TryGetProperty("commit", out var commit)
                || commit.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            var did = Text(root, "did");
            var collection = Text(commit, "collection");
            var operation = Text(commit, "operation");
            var rkey = Text(commit, "rkey");
            if (did is null || rkey is null || collection is not (Post or Repost) || operation is not (Create or Delete)
                || !root.TryGetProperty("time_us", out var at) || !at.TryGetInt64(out var timeUs))
            {
                return false;
            }
            string? parent = null, subject = null;
            var forArchive = false;
            if (operation == Create)
            {
                if (!commit.TryGetProperty("record", out var record) || record.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                if (collection == Post && record.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.Object
                    && reply.TryGetProperty("parent", out var to) && to.ValueKind == JsonValueKind.Object)
                {
                    // A reply whose parent can't be read is still a reply: it must not pass for a post.
                    parent = Text(to, "uri") ?? "";
                }
                forArchive = collection == Post && EnglishOrUntagged(record);
                if (collection == Repost)
                {
                    subject = record.TryGetProperty("subject", out var of) && of.ValueKind == JsonValueKind.Object ? Text(of, "uri") : null;
                    if (DidOf(subject) is null || !subject!.Contains($"/{Post}/", StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }
            read = new StreamEvent(did, timeUs, collection, operation, rkey, parent, subject, forArchive);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a post's language tags include English, or it has none. The
    /// tags are what the author's app declared, not what the words are: "en"
    /// and "en-US" are English, a post tagged only otherwise is not, and a
    /// post with no tags, as most posting tools leave it, can't be told.
    /// </summary>
    private static bool EnglishOrUntagged(JsonElement record)
    {
        if (!record.TryGetProperty("langs", out var langs) || langs.ValueKind != JsonValueKind.Array)
        {
            return true;
        }
        var tagged = false;
        foreach (var lang in langs.EnumerateArray())
        {
            if (lang.ValueKind != JsonValueKind.String || lang.GetString() is not { Length: > 0 } tag)
            {
                continue;
            }
            tagged = true;
            if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase) && (tag.Length == 2 || tag[2] == '-'))
            {
                return true;
            }
        }
        return !tagged;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
