using System.Text.Json;
using System.Text.Json.Nodes;
using Social.Images;

namespace Social.Tests;

/// <summary>
/// A stand-in for the site API's image endpoints that behaves as their
/// contract says, over made-up images.
/// </summary>
public sealed class FakeShareImagesApi : IShareImagesApi
{
    private int _versions;
    private int _pictures;

    public Dictionary<Guid, ShareImage> Images { get; } = [];
    public Dictionary<string, StoryCard> Cards { get; } = [];
    public HashSet<string> Published { get; } = [];
    public List<(Guid Image, JsonObject Changes)> Revisions { get; } = [];
    public List<(Guid Image, string? Replaces)> Redraws { get; } = [];
    public int Reads { get; private set; }

    /// <summary>The next call is refused with this.</summary>
    public ShareImageProblem? RefuseNext { get; set; }

    /// <summary>A drawing finishes once the image has been read this many times.</summary>
    public int DrawingTakesReads { get; set; } = 2;

    public static ShareImageProblem Problem(int status, string code, string title, params (string Name, JsonNode? Value)[] facts)
    {
        var problem = new JsonObject
        {
            ["type"] = $"https://projecteuthyna.com/problems/{code}", ["title"] = title, ["status"] = status, ["code"] = code,
        };
        foreach (var (name, value) in facts)
        {
            problem[name] = value;
        }
        return new ShareImageProblem(status, problem);
    }

    public Task<ShareImage> MakeAsync(Guid id, NewImage image, CancellationToken cancellationToken)
    {
        Refuse();
        if (!Images.TryGetValue(id, out var made))
        {
            made = Settle(new ShareImage(
                id, ShareImage.Ready, null, image.Shape ?? "link-card", image.About,
                image.About is null ? null : "Bill · H.R. 9001 · December 8, 2026",
                image.Headline, image.Deck, image.Note, image.Alt,
                image.Picture is null ? null : new ImagePicture(null, image.Picture.Subject, null),
                null, null, JsonSerializer.SerializeToElement(Array.Empty<string>()), [], null),
                drawing: image.Picture is not null);
        }
        return Task.FromResult(made);
    }

    public Task<ShareImage> ReviseAsync(Guid id, JsonObject changes, CancellationToken cancellationToken)
    {
        Refuse();
        Revisions.Add((id, changes));
        var image = Found(id);
        var draw = false;
        foreach (var (name, value) in changes)
        {
            var text = value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            image = name switch
            {
                "headline" => image with { Headline = text! },
                "deck" => image with { Deck = text },
                "note" => image with { Note = text },
                "alt" => image with { Alt = text! },
                "picture" when value is null => image with { Picture = null },
                "picture" => image with { Picture = new ImagePicture(null, value["subject"]!.GetValue<string>(), null) },
                _ => image,
            };
            draw |= name == "picture" && value is not null;
        }
        return Task.FromResult(Settle(image, draw));
    }

    public Task<ShareImage> RedrawAsync(Guid id, string? replaces, CancellationToken cancellationToken)
    {
        Refuse();
        Redraws.Add((id, replaces));
        var image = Found(id);
        return Task.FromResult(image.Picture is { } picture && picture.Id == replaces
            ? Settle(image with { Picture = picture with { Id = null, Url = null } }, drawing: true)
            : image);
    }

    public Task<ShareImage> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        Refuse();
        Reads++;
        var image = Found(id);
        if (image.Status == ShareImage.Drawing && Reads >= DrawingTakesReads)
        {
            var pictureId = $"picture{++_pictures}";
            image = Settle(image with
            {
                Picture = image.Picture! with { Id = pictureId, Url = $"https://store.example.test/pictures/{pictureId}.png" },
            }, drawing: false);
        }
        return Task.FromResult(image);
    }

    public Task<StoryCardSet> SetStoryCardAsync(string slug, Guid image, string version, CancellationToken cancellationToken)
    {
        Refuse();
        var found = Found(image);
        if (found.Version != version)
        {
            throw Problem(409, "version_not_current", "The image has been revised since that version.", ("current", found.Version));
        }
        var card = new StoryCardImage(found.Stored!.Url, found.Stored.Width, found.Stored.Height, found.Alt);
        var published = Published.Contains(slug);
        Cards[slug] = new StoryCard(published, card, image, version, published, published ? null : "not_published");
        return Task.FromResult(new StoryCardSet(published, card));
    }

    public Task<StoryCard> GetStoryCardAsync(string slug, CancellationToken cancellationToken)
    {
        Refuse();
        return Task.FromResult(Cards.GetValueOrDefault(slug)
            ?? new StoryCard(Published.Contains(slug), null, null, null, false, null));
    }

    private ShareImage Found(Guid id) =>
        Images.GetValueOrDefault(id) ?? throw Problem(404, "image_not_found", "There is no such image.");

    private void Refuse()
    {
        if (RefuseNext is { } problem)
        {
            RefuseNext = null;
            throw problem;
        }
    }

    /// <summary>Stores the image as being drawn, or as ready with a new version, preview and stored file.</summary>
    private ShareImage Settle(ShareImage image, bool drawing)
    {
        var version = $"version{++_versions}";
        image = drawing || image.Status == ShareImage.Drawing && image.Picture is { Id: null }
            ? image with { Status = ShareImage.Drawing, Version = null, PreviewUrl = null, Stored = null }
            : image with
            {
                Status = ShareImage.Ready,
                Version = version,
                PreviewUrl = $"https://site.example.test/share/image/{image.Image}/{version}",
                Stored = new StoredImage($"https://store.example.test/images/{image.Image}/{version}.png", version, 1200, 630, 40_000),
            };
        Images[image.Image] = image;
        return image;
    }
}
