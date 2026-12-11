using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Social.Posting;

/// <summary>What the platforms share about a post's text: its links, its length, and the tag on a link to our site.</summary>
public static partial class PostText
{
    [GeneratedRegex("""https?://[^\s<>"]+""")]
    private static partial Regex Url();

    /// <summary>Every URL in the text, without the punctuation that ends a sentence around it.</summary>
    public static IEnumerable<(int Index, string Url)> Urls(string text)
    {
        foreach (Match match in Url().Matches(text))
        {
            yield return (match.Index, match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '\''));
        }
    }

    /// <summary>Length as a reader counts it: an emoji or an accented letter is one.</summary>
    public static int Length(string text) => new StringInfo(text).LengthInTextElements;

    public static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>
    /// A link to our own site with <c>?via=</c> on it, which is how the site
    /// counts the readers a post brought. Any other link as it is, and one
    /// that already says where it is from is left alone.
    /// </summary>
    public static string Tagged(string url, string via, IReadOnlyCollection<string> ourHosts)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !ourHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return url;
        }
        var query = uri.Query.TrimStart('?');
        if (query.Split('&', StringSplitOptions.RemoveEmptyEntries).Any(p => p == "via" || p.StartsWith("via=", StringComparison.Ordinal)))
        {
            return url;
        }
        var builder = new UriBuilder(uri) { Query = query.Length == 0 ? $"via={via}" : $"{query}&via={via}" };
        return builder.Uri.ToString();
    }

    /// <summary>An https link to a public host, or what is wrong with it.</summary>
    public static string? LinkProblem(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return $"link has to be a whole https URL, and \"{link}\" isn't one.";
        }
        if (uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return $"link has to point at a public site, and \"{uri.Host}\" isn't one.";
        }
        return null;
    }

    public static string Excerpt(string? text, int length = 160)
    {
        var flat = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= length ? flat : flat[..length] + "…";
    }
}
