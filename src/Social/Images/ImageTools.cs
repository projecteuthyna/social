using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Polly;
using Social.Mcp;

namespace Social.Images;

/// <summary>
/// The tools an agent makes images with, and sets a story's share card. The
/// site's API does the work: it sets the type, draws the picture and stores
/// the PNG. Nothing here posts.
/// </summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.ImagesWrite)]
public sealed class ImageTools(IShareImagesApi api, IOptions<ImagesOptions> options, TimeProvider time)
{
    [McpServerTool(
        Name = "make_image", Title = "Make an image",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Makes an image to post: a headline, optionally a deck and a note under it, and optionally a picture. " +
        "You supply the words and, for a picture, one sentence naming what to draw; the site sets the type and " +
        "draws the picture in the house look. An image without a picture comes back ready. An image with one " +
        "comes back with status drawing: call get_image until it is ready. Words that don't fit are refused, " +
        "saying by how many lines. Pictures are capped by the day; if the cap is reached, make the image without " +
        "one. Making an image publishes nothing. Show the person you're working with its previewUrl and its alt " +
        "text before it is used.")]
    public Task<ImageResult> MakeImageAsync(
        string headline,
        string alt,
        [Description("Needed if the image is to be a story's card.")]
        ImageAbout? about = null,
        string? deck = null,
        string? note = null,
        [Description("Leave out for an image of words only.")]
        string? picture = null,
        string? shape = null,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            Require(headline, nameof(headline));
            Require(alt, nameof(alt));
            var image = new NewImage(
                about, headline, Given(deck), Given(note), alt,
                Given(picture) is { } subject ? new NewPicture(subject) : null, Given(shape));
            return Result(await api.MakeAsync(Guid.NewGuid(), image, cancellationToken));
        });

    [McpServerTool(
        Name = "revise_image", Title = "Revise an image",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Changes an image: give only what changes. Anything left out stays as it is, the picture included. " +
        "Changing words keeps the picture; a new picture subject draws a new picture, which counts against the " +
        "caps. To take away the deck, the note or the picture, name it in remove. Every change is a new version " +
        "with a new previewUrl, so show the new preview before the image is used.")]
    public Task<ImageResult> ReviseImageAsync(
        [Description("The image's id.")] Guid image,
        [Description("Leave out to keep the headline.")] string? headline = null,
        [Description("Leave out to keep the deck.")] string? deck = null,
        [Description("Leave out to keep the note.")] string? note = null,
        [Description("Leave out to keep the alt text. Change it when the words or the picture change.")] string? alt = null,
        [Description("Leave out to keep the picture. A different subject draws a new picture.")] string? picture = null,
        [Description("Leave out to keep what the image is about.")] ImageAbout? about = null,
        [Description("Leave out to keep the shape.")] string? shape = null,
        [Description("Parts to take away.")] ImagePart[]? remove = null,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            var changes = new JsonObject();
            void Change(string name, string? value)
            {
                if (Given(value) is { } given)
                {
                    changes[name] = given;
                }
            }
            Change("headline", headline);
            Change("deck", deck);
            Change("note", note);
            Change("alt", alt);
            Change("shape", shape);
            if (Given(picture) is { } subject)
            {
                changes["picture"] = new JsonObject { ["subject"] = subject };
            }
            if (about is not null)
            {
                changes["about"] = new JsonObject
                {
                    ["jurisdiction"] = about.Jurisdiction, ["bill"] = about.Bill, ["vote"] = about.Vote,
                };
            }
            foreach (var part in (remove ?? []).Select(r => r.ToString().ToLowerInvariant()))
            {
                if (changes.ContainsKey(part))
                {
                    throw new McpException($"{part} is both given and in remove. Which is it?");
                }
                changes[part] = null;
            }
            if (changes.Count == 0)
            {
                throw new McpException("Nothing to change: give at least one field, or name a part in remove.");
            }
            return Result(await api.ReviseAsync(image, changes, cancellationToken));
        });

    [McpServerTool(
        Name = "redraw_image", Title = "Redraw an image's picture",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Draws the image's picture again from the same subject, for when the drawing came out wrong and the " +
        "subject is right. Name the picture being replaced, so that a repeated call can't draw twice. Each " +
        "drawing counts against the caps. The image comes back with status drawing: call get_image until it is " +
        "ready. To draw something else, give revise_image a new picture subject instead.")]
    public Task<ImageResult> RedrawImageAsync(
        [Description("The image's id.")] Guid image,
        [Description("The id of the picture to replace, as the image gives it in picture.id. Leave out only when picture.id is null, after a drawing that failed.")]
        string? replaces = null,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            var redrawn = await api.RedrawAsync(image, Given(replaces), cancellationToken);
            return redrawn.Status == ShareImage.Drawing
                ? Result(redrawn)
                : new ImageResult(redrawn,
                    $"Nothing was drawn: replaces didn't name the image's current picture, which is " +
                    $"{redrawn.Picture?.Id ?? "null"}. If a new drawing is still wanted, call again naming it.");
        });

    [McpServerTool(
        Name = "get_image", Title = "Read an image",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The image as it stands: its words, its status (ready, drawing or failed), and when ready its version, " +
        "previewUrl and stored file. While a picture is being drawn this waits a few seconds for it before " +
        "answering, so calling it again is the way to wait. A drawing can take a few minutes.")]
    public Task<ImageResult> GetImageAsync(
        [Description("The image's id.")] Guid image,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            var current = await api.GetAsync(image, cancellationToken);
            for (var look = 0; look < options.Value.Polls && current.Status == ShareImage.Drawing; look++)
            {
                await Task.Delay(options.Value.PollInterval, time, cancellationToken);
                current = await api.GetAsync(image, cancellationToken);
            }
            return Result(current);
        });

    [McpServerTool(
        Name = "set_story_card", Title = "Set a story's card",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Sets an image as a story's share card: the picture a link to the story shows on Bluesky, Facebook and " +
        "Threads. This changes the public site, so call it only once the person you're working with has seen " +
        "this version's preview and said yes. The image must be ready, be about a bill or roll call, and be at " +
        "the version named. The story need not be published yet, and setting the card before it publishes is " +
        "better: the story then goes live with its card. It replaces any card the story has.")]
    public Task<StoryCardSetResult> SetStoryCardAsync(
        [Description("The story's slug, as its URL has it. A story's slug is its Newsroom work item's id, so it is known before the story is published.")]
        string story,
        [Description("The image's id.")] Guid image,
        [Description("The version that was looked at and approved. If the image has been revised since, the call is refused.")]
        string version,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            Require(story, nameof(story));
            Require(version, nameof(version));
            var set = await api.SetStoryCardAsync(story.Trim(), image, version.Trim(), cancellationToken);
            return new StoryCardSetResult(set.Published, set.ShareImage, set.Published
                ? "The story is published and its page now names this card. Facebook keeps the tags it read " +
                  "first: if the link was shared there before now, its Sharing Debugger has to re-read the URL."
                : "The card is set and waits for the story. No story is published at this slug yet, and a " +
                  "mistyped slug looks the same, so check the slug. Once the story is published, get_story_card " +
                  "says whether its page carries the card.");
        });

    [McpServerTool(
        Name = "get_story_card", Title = "Read a story's card",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Whether a story has a share card, which image and version it came from, and whether the story's page " +
        "is carrying it. A card is not carried when the story isn't published yet (not_published), or when " +
        "the story doesn't cite the bill or roll call the image is about (about_not_cited): then the link shows " +
        "the site's plain card. For checking after a story publishes, and for finding the image to revise. A " +
        "card set before these tools existed has no image.")]
    public Task<StoryCard> GetStoryCardAsync(
        [Description("The story's slug, as its URL has it.")] string story,
        CancellationToken cancellationToken = default) =>
        Call(() =>
        {
            Require(story, nameof(story));
            return api.GetStoryCardAsync(story.Trim(), cancellationToken);
        });

    private static ImageResult Result(ShareImage image) => new(image, image.Status switch
    {
        ShareImage.Drawing =>
            "The picture is being drawn. Call get_image until status is ready or failed; it can take a few minutes.",
        ShareImage.Failed =>
            "The image failed: failure says why. revise_image or redraw_image tries again.",
        _ =>
            "Show the person you're working with previewUrl, and the alt text beside it: the preview doesn't " +
            "show the alt. Use the image only at a version they have seen.",
    });

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException($"{name} is needed.");
        }
    }

    /// <summary>Runs a call to the API, and puts a refusal in words an agent can act on.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ShareImageProblem problem)
        {
            throw new McpException(Refusals.Say(problem));
        }
        catch (ShareImagesAccessException)
        {
            throw new McpException(
                "The site's API didn't accept the social service's identity. That is a fault in how the service " +
                "is set up, and trying again won't help: tell the person you're working with.");
        }
        catch (Exception e) when (e is HttpRequestException or ExecutionRejectedException)
        {
            throw new McpException(
                "The site's API didn't answer. Nothing is drawn twice by asking again, so try again in a minute.");
        }
    }
}

/// <summary>The parts of an image that can be taken away.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImagePart>))]
public enum ImagePart
{
    [JsonStringEnumMemberName("deck")] Deck,
    [JsonStringEnumMemberName("note")] Note,
    [JsonStringEnumMemberName("picture")] Picture,
}

/// <summary>An image, and what to do next with it.</summary>
public sealed record ImageResult(ShareImage Image, string Next);

public sealed record StoryCardSetResult(bool Published, StoryCardImage ShareImage, string Next);

/// <summary>The API's refusals, as the tools say them: what happened, what to do, and the code and its facts.</summary>
public static class Refusals
{
    public static string Say(ShareImageProblem problem)
    {
        var advice = problem.Code switch
        {
            "headline_too_long" or "deck_too_long" or "note_too_long" =>
                $"It needs {problem.Fact("linesNeeded")} lines and {problem.Fact("linesAllowed")} fit. Shorten it.",
            "daily_drawing_cap" =>
                $"All {problem.Fact("cap")} of today's drawings are used; more can be drawn after " +
                $"{problem.Fact("resetsAt")}. Make the image without a picture, or wait.",
            "image_drawing_cap" =>
                $"This image has had all {problem.Fact("cap")} of its drawings. Keep the picture it has, remove " +
                "it, or make a new image.",
            "drawing_in_progress" =>
                "Call get_image until the image is ready or failed, then ask again.",
            "image_not_ready" =>
                $"The image is {problem.Fact("status")}. Call get_image until it is ready, and show its preview first.",
            "version_not_current" =>
                $"The image has been revised since; its version is now {problem.Fact("current")}. Show that " +
                "version's preview before setting it.",
            "about_missing" =>
                "Give the image an about with revise_image: the bill or roll call the story is on.",
            "about_not_cited" =>
                $"The story cites {problem.Fact("cites")}. The image has to be about one of those.",
            "not_a_story_slug" =>
                "A story's slug is its Newsroom work item's id, as the story's URL has it.",
            "no_picture" =>
                "Give revise_image a picture subject to draw one.",
            "render_unavailable" =>
                "Nothing was made or changed. Try again in a minute.",
            _ => null,
        };
        var facts = string.Concat(problem.Facts.Select(f => $", {f.Key}: {f.Value?.ToJsonString() ?? "null"}"));
        return $"{problem.Title}{(advice is null ? "" : " " + advice)} [code: {problem.Code}{facts}]";
    }
}
