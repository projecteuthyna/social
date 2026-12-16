using System.Text;
using System.Text.Json;

namespace Social.Listening;

/// <summary>
/// One event from Jetstream that the service acts on: a new post or a new
/// repost.
/// </summary>
/// <param name="Did">The account whose record it is.</param>
/// <param name="TimeUs">Jetstream's time for the event, in microseconds. It is also the cursor.</param>
/// <param name="RespondsTo">
/// The accounts this record answers: for a post, whose post it replies to and whose it quotes; for a repost, whose
/// post it reposts. Never the record's own account.
/// </param>
/// <param name="IsReply">For a post, whether it replies to another account's post. A reply to the author's own post carries a thread on, and isn't one.</param>
/// <param name="LinkHost">For a post that carries a link, the site the link goes to.</param>
/// <param name="Words">For a post, what there is to read in it. See <see cref="PostWords"/>.</param>
/// <param name="ForArchive">For a post, whether we keep it: it is tagged English, or has no language tag.</param>
public readonly record struct StreamEvent(
    string Did, long TimeUs, string Collection, string Rkey, IReadOnlyList<string> RespondsTo, bool IsReply, string? LinkHost,
    string Words, bool ForArchive)
{
    public const string Post = "app.bsky.feed.post";
    public const string Repost = "app.bsky.feed.repost";
    private const string Create = "create";
    private const string LinkFacet = "app.bsky.richtext.facet#link";

    public bool IsPost => Collection == Post;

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
            if (Text(root, "kind") != "commit" || !Object(root, "commit", out var commit))
            {
                return false;
            }
            var did = Text(root, "did");
            var collection = Text(commit, "collection");
            var rkey = Text(commit, "rkey");
            if (did is null || rkey is null || collection is not (Post or Repost) || Text(commit, "operation") != Create
                || !root.TryGetProperty("time_us", out var at) || !at.TryGetInt64(out var timeUs)
                || !Object(commit, "record", out var record))
            {
                return false;
            }
            if (collection == Repost)
            {
                var subject = Object(record, "subject", out var of) ? Text(of, "uri") : null;
                if (DidOf(subject) is not { } reposted || !subject!.Contains($"/{Post}/", StringComparison.Ordinal))
                {
                    return false;
                }
                read = new StreamEvent(did, timeUs, collection, rkey, reposted == did ? [] : [reposted], false, null, "", false);
                return true;
            }

            var respondsTo = new List<string>(2);
            var isReply = false;
            if (Object(record, "reply", out var reply))
            {
                // A reply whose parent can't be read is still a reply: it must not pass for a post of the author's own.
                var parent = Object(reply, "parent", out var to) ? DidOf(Text(to, "uri")) : null;
                isReply = parent != did;
                if (parent is not null && parent != did)
                {
                    respondsTo.Add(parent);
                }
            }
            var embed = Object(record, "embed", out var carried) ? carried : default;
            if (QuotedDid(embed) is { } quoted && quoted != did && !respondsTo.Contains(quoted))
            {
                respondsTo.Add(quoted);
            }
            read = new StreamEvent(
                did, timeUs, collection, rkey, respondsTo, isReply, LinkOf(record, embed), PostWords.Of(record, embed),
                EnglishOrUntagged(record));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Whose post a post quotes. A quote that also carries a link or pictures holds the quoted post one level down.</summary>
    private static string? QuotedDid(JsonElement embed)
    {
        if (!Object(embed, "record", out var record))
        {
            return null;
        }
        return DidOf(Text(record, "uri")) ?? (Object(record, "record", out var inner) ? DidOf(Text(inner, "uri")) : null);
    }

    /// <summary>The site a post's link goes to: its link card's, or else the first link in its words.</summary>
    private static string? LinkOf(JsonElement record, JsonElement embed)
    {
        var link = External(embed) is { } card ? Text(card, "uri") : null;
        if (link is null && record.TryGetProperty("facets", out var facets) && facets.ValueKind == JsonValueKind.Array)
        {
            foreach (var facet in facets.EnumerateArray())
            {
                if (facet.ValueKind != JsonValueKind.Object || !facet.TryGetProperty("features", out var features)
                    || features.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var feature in features.EnumerateArray())
                {
                    if (feature.ValueKind == JsonValueKind.Object && Text(feature, "$type") == LinkFacet && Text(feature, "uri") is { } found)
                    {
                        link = found;
                        break;
                    }
                }
                if (link is not null)
                {
                    break;
                }
            }
        }
        if (link is null || !System.Uri.TryCreate(link, UriKind.Absolute, out var address) || address.Host.Length is 0 or > 100)
        {
            return null;
        }
        var host = address.Host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    /// <summary>A post's link card: its own, or the one beside a quoted post.</summary>
    internal static JsonElement? External(JsonElement embed)
    {
        if (Object(embed, "external", out var card))
        {
            return card;
        }
        return Object(embed, "media", out var media) && Object(media, "external", out var beside) ? beside : null;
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

    internal static bool Object(JsonElement element, string name, out JsonElement found)
    {
        found = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out found) && found.ValueKind == JsonValueKind.Object;
    }

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// The words of a post, as the scoring reads them: what its author wrote, the
/// title and description of the link it carries, and the descriptions of its
/// pictures. A news account's post is often a few words and a link, and the
/// link's card says what the story is. All of it is in the post's own record,
/// so nothing is asked of Bluesky to read a post.
/// </summary>
public static class PostWords
{
    public static string Of(JsonElement record, JsonElement embed)
    {
        var words = new StringBuilder();
        Add(words, StreamEvent.Text(record, "text"));
        if (StreamEvent.External(embed) is { } card)
        {
            Add(words, StreamEvent.Text(card, "title"));
            Add(words, StreamEvent.Text(card, "description"));
        }
        Pictures(words, embed);
        if (StreamEvent.Object(embed, "media", out var media))
        {
            Pictures(words, media);
        }
        return words.ToString();
    }

    private static void Pictures(StringBuilder words, JsonElement embed)
    {
        if (embed.ValueKind != JsonValueKind.Object || !embed.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var image in images.EnumerateArray())
        {
            Add(words, StreamEvent.Text(image, "alt"));
        }
    }

    private static void Add(StringBuilder words, string? more)
    {
        if (!string.IsNullOrWhiteSpace(more))
        {
            words.Append(words.Length > 0 ? "\n" : "").Append(more.Trim());
        }
    }
}
