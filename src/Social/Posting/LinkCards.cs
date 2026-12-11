using System.Net;
using System.Text.RegularExpressions;

namespace Social.Posting;

/// <summary>What a page says a link to it should show: its Open Graph title, description and image.</summary>
public sealed record LinkCard(string Url, string Title, string Description, string? Image);

/// <summary>Reads pages' cards, and fetches the pictures that go out with a post.</summary>
public interface ILinkCards
{
    /// <summary>The card of the page at <paramref name="url"/>. A <see cref="CheckProblem"/> when it can't be read or the page has none.</summary>
    Task<LinkCard> ReadAsync(string url, CancellationToken cancellationToken);

    /// <summary>A picture's bytes and type. A <see cref="PlatformBusy"/> when it can't be fetched.</summary>
    Task<(byte[] Bytes, string ContentType)> FetchAsync(string url, CancellationToken cancellationToken);
}

public sealed partial class LinkCards(IHttpClientFactory clients) : ILinkCards
{
    public const string HttpClient = "link-cards";
    private const int MaxPage = 2_000_000;
    private const int MaxPicture = 8_000_000;

    [GeneratedRegex("""<meta\b[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex Meta();

    [GeneratedRegex("""([\w:-]+)\s*=\s*(?:"([^"]*)"|'([^']*)')""")]
    private static partial Regex Attribute();

    public async Task<LinkCard> ReadAsync(string url, CancellationToken cancellationToken)
    {
        string page;
        try
        {
            using var response = await clients.CreateClient(HttpClient).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new CheckProblem($"The page at {url} answered {(int)response.StatusCode}, so its card couldn't be read.");
            }
            page = System.Text.Encoding.UTF8.GetString(await Limited(response, MaxPage, cancellationToken));
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new CheckProblem($"The page at {url} didn't answer, so its card couldn't be read.");
        }
        var og = Parse(page);
        if (!og.TryGetValue("title", out var title) || string.IsNullOrWhiteSpace(title))
        {
            throw new CheckProblem($"The page at {url} has no card: it gives no og:title.");
        }
        og.TryGetValue("image", out var image);
        return new LinkCard(
            url, title, og.GetValueOrDefault("description", ""),
            string.IsNullOrWhiteSpace(image) ? null : new Uri(new Uri(url), image).ToString());
    }

    public static Dictionary<string, string> Parse(string page)
    {
        var og = new Dictionary<string, string>();
        foreach (Match meta in Meta().Matches(page))
        {
            var attributes = Attribute().Matches(meta.Value)
                .GroupBy(a => a.Groups[1].Value.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First().Groups[2].Success ? g.First().Groups[2].Value : g.First().Groups[3].Value);
            var key = attributes.GetValueOrDefault("property") ?? attributes.GetValueOrDefault("name");
            if (key is "og:title" or "og:description" or "og:image" && attributes.TryGetValue("content", out var content)
                && content.Length > 0)
            {
                og.TryAdd(key[3..], WebUtility.HtmlDecode(content));
            }
        }
        return og;
    }

    public async Task<(byte[] Bytes, string ContentType)> FetchAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await clients.CreateClient(HttpClient).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new PlatformBusy($"The picture at {url} answered {(int)response.StatusCode}.");
            }
            return (await Limited(response, MaxPicture, cancellationToken),
                response.Content.Headers.ContentType?.MediaType ?? "image/png");
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new PlatformBusy($"The picture at {url} didn't answer.");
        }
    }

    private static async Task<byte[]> Limited(HttpResponseMessage response, int max, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > max)
            {
                throw new HttpRequestException("The response is larger than the service reads.");
            }
        }
        return buffer.ToArray();
    }
}
