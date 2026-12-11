using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Azure.Core;

namespace Social.Images;

public sealed class ImagesOptions
{
    /// <summary>The site's API, which makes, draws and stores images.</summary>
    public Uri ApiBaseUrl { get; set; } = new("https://projecteuthyna.com/");

    /// <summary>The scope the service's identity asks for to call the API's writing endpoints.</summary>
    public string Scope { get; set; } = "";

    /// <summary>How long get_image waits between looks at an image whose picture is being drawn.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>How many more looks get_image takes before it answers "still drawing".</summary>
    public int Polls { get; set; } = 5;
}

/// <summary>
/// The site API's service endpoints for share images and a story's card. Every
/// call is safe to repeat: the API draws nothing twice for a repeated request.
/// A refusal is a <see cref="ShareImageProblem"/>.
/// </summary>
public interface IShareImagesApi
{
    Task<ShareImage> MakeAsync(Guid id, NewImage image, CancellationToken cancellationToken);

    /// <summary>Changes the fields in <paramref name="changes"/> and no others; a null value removes the field.</summary>
    Task<ShareImage> ReviseAsync(Guid id, JsonObject changes, CancellationToken cancellationToken);

    Task<ShareImage> RedrawAsync(Guid id, string? replaces, CancellationToken cancellationToken);

    Task<ShareImage> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<StoryCardSet> SetStoryCardAsync(string slug, Guid image, string version, CancellationToken cancellationToken);

    Task<StoryCard> GetStoryCardAsync(string slug, CancellationToken cancellationToken);
}

public sealed class ShareImagesApi(HttpClient http) : IShareImagesApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task<ShareImage> MakeAsync(Guid id, NewImage image, CancellationToken cancellationToken) =>
        Send<ShareImage>(HttpMethod.Put, $"api/share/images/{id}", JsonContent.Create(image, options: Json), cancellationToken);

    public Task<ShareImage> ReviseAsync(Guid id, JsonObject changes, CancellationToken cancellationToken) =>
        Send<ShareImage>(HttpMethod.Patch, $"api/share/images/{id}", JsonContent.Create(changes), cancellationToken);

    public Task<ShareImage> RedrawAsync(Guid id, string? replaces, CancellationToken cancellationToken) =>
        Send<ShareImage>(
            HttpMethod.Post, $"api/share/images/{id}/redraw",
            JsonContent.Create(new JsonObject { ["replaces"] = replaces }), cancellationToken);

    public Task<ShareImage> GetAsync(Guid id, CancellationToken cancellationToken) =>
        Send<ShareImage>(HttpMethod.Get, $"api/share/images/{id}", null, cancellationToken);

    public Task<StoryCardSet> SetStoryCardAsync(string slug, Guid image, string version, CancellationToken cancellationToken) =>
        Send<StoryCardSet>(
            HttpMethod.Put, $"api/stories/{Uri.EscapeDataString(slug)}/card",
            JsonContent.Create(new JsonObject { ["image"] = image, ["version"] = version }), cancellationToken);

    public Task<StoryCard> GetStoryCardAsync(string slug, CancellationToken cancellationToken) =>
        Send<StoryCard>(HttpMethod.Get, $"api/stories/{Uri.EscapeDataString(slug)}/card", null, cancellationToken);

    private async Task<T> Send<T>(HttpMethod method, string path, HttpContent? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new InvalidOperationException($"The API returned nothing for {path}.");
        }
        throw await Refusal(response, cancellationToken);
    }

    /// <summary>The API's refusal as it gave it; anything that isn't one of its problems is a failed request.</summary>
    private static async Task<Exception> Refusal(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ShareImagesAccessException(response.StatusCode);
        }
        try
        {
            if (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken) is { } problem
                && problem["code"]?.GetValueKind() == JsonValueKind.String)
            {
                return new ShareImageProblem((int)response.StatusCode, problem);
            }
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
        }
        return new HttpRequestException($"The API answered {(int)response.StatusCode}.", null, response.StatusCode);
    }
}

/// <summary>The API didn't accept the service's identity: the role or its assignment is missing.</summary>
public sealed class ShareImagesAccessException(HttpStatusCode status)
    : Exception($"The API answered {(int)status} to the service's identity.");

/// <summary>A refusal from the API: RFC 9457 problem details with a stable code and its facts.</summary>
public sealed class ShareImageProblem(int status, JsonObject problem)
    : Exception(problem["title"]?.GetValue<string>() ?? problem["code"]!.GetValue<string>())
{
    private static readonly HashSet<string> Envelope = ["type", "title", "status", "code", "detail", "instance", "traceId"];

    public int Status { get; } = status;
    public string Code { get; } = problem["code"]!.GetValue<string>();
    public string Title => Message;

    /// <summary>The facts that go with the code, such as linesAllowed and linesNeeded.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Facts { get; } =
        problem.Where(p => !Envelope.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value?.DeepClone());

    public string? Fact(string name) => Facts.GetValueOrDefault(name) switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        var node => node.ToJsonString(),
    };
}

/// <summary>Signs the service's calls with its managed identity's token for the API. No keys.</summary>
public sealed class ApiTokenHandler(TokenCredential credential, string scope) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await base.SendAsync(request, cancellationToken);
    }
}

// The API's shapes.

public sealed record ImageAbout(
    [property: JsonRequired] string Jurisdiction, string? Bill = null, string? Vote = null);

public sealed record NewPicture(string Subject);

public sealed record NewImage(
    ImageAbout? About, string Headline, string? Deck, string? Note, string Alt, NewPicture? Picture, string? Shape);

public sealed record ShareImage(
    Guid Image, string Status, string? Version, string Shape, ImageAbout? About, string? Eyebrow,
    string Headline, string? Deck, string? Note, string Alt, ImagePicture? Picture, string? PreviewUrl,
    StoredImage? Stored, JsonElement? Warnings, IReadOnlyList<string>? CardOf, JsonElement? Failure)
{
    public const string Ready = "ready";
    public const string Drawing = "drawing";
    public const string Failed = "failed";
}

public sealed record ImagePicture(string? Id, string Subject, string? Url);

public sealed record StoredImage(string Url, string Sha256, int Width, int Height, int Bytes);

public sealed record StoryCardImage(string Url, int Width, int Height, string Alt);

public sealed record StoryCardSet(bool Published, StoryCardImage ShareImage);

public sealed record StoryCard(
    bool Published, StoryCardImage? ShareImage, Guid? Image, string? Version, bool Carried, string? NotCarriedBecause);
