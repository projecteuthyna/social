using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Listening;
using Social.Mcp;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Desk;

/// <summary>
/// What the Social Desk's pages ask the service for: the channels and their
/// definitions, a channel's posts as pointers with their scores and marks, why
/// a post scored as it did, marking a post, and what the service has counted
/// of an account. A post's words never pass through here: the
/// browser reads each post from Bluesky. Everything public a person does on
/// Bluesky from the desk goes from their browser to Bluesky, not through the
/// service.
/// </summary>
public static class DeskApi
{
    /// <summary>Reading: any holder of <see cref="McpRoles.Read"/>.</summary>
    public const string ReadPolicy = "DeskRead";

    /// <summary>Marking posts and changing a channel: the role that posting asks for.</summary>
    public const string WritePolicy = "DeskWrite";

    private const int MaxPostUri = 512;

    public static IServiceCollection AddDesk(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(ReadPolicy, p => p.RequireAuthenticatedUser().RequireRole(McpRoles.Read, McpRoles.PostsWrite))
            .AddPolicy(WritePolicy, p => p.RequireAuthenticatedUser().RequireRole(McpRoles.PostsWrite));
        return services;
    }

    public static IEndpointRouteBuilder MapDeskApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/desk/api").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (CheckProblem problem)
            {
                return Problem(problem.Message, StatusCodes.Status400BadRequest);
            }
            catch (Exception e) when (e is PlatformRefused or SignInFailed or PlatformBusy)
            {
                return Problem($"{e.Message} Nothing was changed.", StatusCodes.Status502BadGateway);
            }
            catch (Exception e) when (e is DbException or Azure.Identity.AuthenticationFailedException or TimeoutException)
            {
                return Problem("The service's database didn't answer, so nothing was read or changed.", StatusCodes.Status503ServiceUnavailable);
            }
        });

        api.MapGet("/me", (HttpContext http) => Results.Json(new
        {
            name = http.User.Identity?.Name,
            canChange = http.User.IsInRole(McpRoles.PostsWrite),
        })).RequireAuthorization(ReadPolicy);

        api.MapGet("/channels", async (IListeningStore store, Scorer scorer, CancellationToken cancellationToken) =>
        {
            // Read now, so a mark just made is among the examples the agreement counts.
            await scorer.RefreshAsync(cancellationToken);
            var channels = new List<ChannelStatus>();
            foreach (var channel in scorer.Channels.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                channels.Add(await ListeningTools.StatusAsync(channel, scorer, store, cancellationToken));
            }
            return Results.Json(new { scoring = scorer.Ready, margin = Math.Round(scorer.Margin, 3), channels });
        }).RequireAuthorization(ReadPolicy);

        api.MapPut("/channel", async (ChannelRequest request, IListeningStore store, Scorer scorer, CancellationToken cancellationToken) =>
        {
            var key = (request.Channel ?? "").Trim();
            if (key.Length is 0 or > 40 || key.Any(c => c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')))
            {
                throw new CheckProblem("channel is a channel's key: up to 40 lower-case letters, digits and hyphens.");
            }
            await scorer.RefreshAsync(cancellationToken);
            var was = scorer.Channels.GetValueOrDefault(key);
            var name = (request.Name ?? was?.Name ?? "").Trim();
            if (name.Length is 0 or > 80)
            {
                throw new CheckProblem("name is the channel's name, up to 80 characters.");
            }
            if (request.Line is < -1 or > 1 || request.MinCloseness is < -1 or > 1)
            {
                throw new CheckProblem("line and minCloseness are between -1 and 1.");
            }
            var set = await scorer.SetChannelAsync(
                key, name, ListeningTools.Lines(request.Belongs, "belongs"), ListeningTools.Lines(request.DoesNotBelong, "doesNotBelong"),
                request.Line, request.MinCloseness, cancellationToken);
            return Results.Json(await ListeningTools.StatusAsync(set, scorer, store, cancellationToken));
        }).RequireAuthorization(WritePolicy);

        api.MapGet("/posts", async (
            string? channel, string? view, bool? unmarked, string? cursor, int? limit,
            IListeningStore store, Scorer scorer, CancellationToken cancellationToken) =>
        {
            var which = (view ?? "in").Trim().ToLowerInvariant() switch
            {
                "in" => ChannelView.In,
                "outside" => ChannelView.Outside,
                _ => throw new CheckProblem("view is \"in\" or \"outside\"."),
            };
            long? beforeUs = null;
            string? beforeUri = null;
            if (!string.IsNullOrEmpty(cursor))
            {
                if (cursor.IndexOf(':') is > 0 and var colon && long.TryParse(cursor[..colon], out var atUs))
                {
                    (beforeUs, beforeUri) = (atUs, PostUri(cursor[(colon + 1)..]));
                }
                else
                {
                    throw new CheckProblem("The cursor isn't one this service gave.");
                }
            }
            await scorer.RefreshAsync(cancellationToken);
            var asked = Channel(scorer, channel);
            var bar = asked.Bar(scorer.Margin);
            var size = Math.Clamp(limit ?? 25, 1, 50);
            var page = await store.PageAsync(asked.Key, which, bar, unmarked ?? false, size, beforeUs, beforeUri, cancellationToken);
            var marks = await store.MarksAsync(asked.Key, [.. page.Select(p => p.PostUri)], cancellationToken);
            var counts = await store.CountsAsync(asked.Key, bar, cancellationToken);
            var agreement = scorer.Agreement(asked);
            return Results.Json(new
            {
                posts = page.Select(p => new
                {
                    post = p.PostUri,
                    by = p.AuthorDid,
                    at = DateTimeOffset.FromUnixTimeMilliseconds(p.AtUs / 1000),
                    why = p.Why,
                    score = Math.Round(p.Score, 3),
                    closeness = Math.Round(p.Closeness, 3),
                    mark = marks.GetValueOrDefault(p.PostUri),
                }),
                cursor = page.Count == size ? $"{page[^1].AtUs}:{page[^1].PostUri}" : null,
                counts = new
                {
                    @in = new { all = counts.In.All, unmarked = counts.In.Unmarked },
                    outside = new { all = counts.Outside.All, unmarked = counts.Outside.Unmarked },
                },
                agreement = new { agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept },
                rescoring = scorer.Rescoring(asked.Key),
            });
        }).RequireAuthorization(ReadPolicy);

        api.MapGet("/why", async (string? channel, string? post, IListeningStore store, Scorer scorer, CancellationToken cancellationToken) =>
        {
            var uri = PostUri(post);
            await scorer.RefreshAsync(cancellationToken);
            var asked = Channel(scorer, channel);
            var kept = await store.PostAsync(asked.Key, uri, cancellationToken);
            var vector = await store.VectorAsync(uri, cancellationToken);
            if (vector is null)
            {
                return Results.Json(new
                {
                    scored = false, line = Math.Round(asked.Line, 3), minCloseness = Math.Round(asked.MinCloseness, 3),
                    belongs = Array.Empty<object>(), doesNotBelong = Array.Empty<object>(),
                });
            }
            // The examples as they stand now, never counting the post's own mark.
            var verdict = scorer.Judge(asked, vector, uri);
            var marked = scorer.Examples.Where(e => e.Channel == asked.Key).ToDictionary(e => e.PostUri, e => e.At, StringComparer.Ordinal);
            object Near(Near near) => new
            {
                post = near.PostUri,
                sentence = near.Sentence,
                similarity = Math.Round(near.Similarity, 3),
                markedAt = near.PostUri is { } example && marked.TryGetValue(example, out var at) ? at : (DateTimeOffset?)null,
            };
            return Results.Json(new
            {
                scored = true,
                why = kept?.Why,
                score = kept is null ? (double?)null : Math.Round(kept.Score, 3),
                now = Math.Round(verdict.Score, 3),
                closeness = Math.Round(verdict.Closeness, 3),
                line = Math.Round(asked.Line, 3),
                minCloseness = Math.Round(asked.MinCloseness, 3),
                belongs = verdict.Belongs.Select(Near),
                doesNotBelong = verdict.DoesNotBelong.Select(Near),
            });
        }).RequireAuthorization(ReadPolicy);

        api.MapPost("/marks", async (
            MarkRequest request, HttpContext http, IListeningStore store, Scorer scorer, TimeProvider time, CancellationToken cancellationToken) =>
        {
            var uri = PostUri(request.Post);
            var mark = (request.Mark ?? "").Trim().ToLowerInvariant();
            if (mark is not (Marks.More or Marks.Less or Marks.None))
            {
                throw new CheckProblem("mark is \"more\", \"less\" or \"none\".");
            }
            await scorer.RefreshAsync(cancellationToken);
            var asked = Channel(scorer, request.Channel);
            // A mark makes the post an example, and an example is the post's numbers: a post we don't hold can't be one.
            if (await store.VectorAsync(uri, cancellationToken) is null)
            {
                throw new CheckProblem("The service doesn't hold that post, so it can't be marked.");
            }
            await store.MarkAsync(new ChannelMark(asked.Key, uri, mark, Viewer(http), time.GetUtcNow()), cancellationToken);
            await scorer.RefreshAsync(cancellationToken);
            scorer.RescoreFromStart(asked.Key);
            var agreement = scorer.Agreement(asked);
            return Results.Json(new
            {
                post = uri,
                mark = mark == Marks.None ? null : mark,
                agreement = new { agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept },
            });
        }).RequireAuthorization(WritePolicy);

        // What the service has counted of an account, and so why its posts are scored or aren't.
        api.MapGet("/account", (string? did, Tallies tallies, IOptions<ListeningOptions> options, TimeProvider time) =>
        {
            var nowUs = time.GetUtcNow().ToUnixTimeMilliseconds() * 1000;
            var gate = options.Value.Gate;
            var since = tallies.SinceUs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(tallies.SinceUs / 1000) : (DateTimeOffset?)null;
            if (tallies.Of(Did(did), nowUs) is not { } tally)
            {
                return Results.Json(new { counted = false, countingSince = since, halfLifeDays = gate.HalfLifeDays, drawOneIn = gate.DrawOneIn });
            }
            return Results.Json(new
            {
                counted = true,
                countingSince = since,
                halfLifeDays = gate.HalfLifeDays,
                drawOneIn = gate.DrawOneIn,
                why = tallies.Why(tally),
                posts = Math.Round(tally.Posts, 1),
                originals = Math.Round(tally.Originals, 1),
                linked = Math.Round(tally.Linked, 1),
                site = tally.Site,
                oneSite = Math.Round(tally.OneSite, 2),
                responsesADay = Math.Round(tallies.ResponsesADay(tally), 1),
                needs = new
                {
                    posts = gate.PublisherPosts, originals = gate.PublisherOriginals, links = gate.PublisherLinks,
                    oneSite = gate.PublisherOneSite, responsesADay = gate.AttentionADay,
                },
            });
        }).RequireAuthorization(ReadPolicy);

        api.MapGet("/link-card", async (string? url, ILinkCards cards, CancellationToken cancellationToken) =>
        {
            var card = await cards.ReadAsync(Link(url), cancellationToken);
            return Results.Json(new { url = card.Url, title = card.Title, description = card.Description, image = card.Image });
        }).RequireAuthorization(WritePolicy);

        // A card's picture, for the browser to hand to Bluesky with the post: another site's picture can't be read from a page.
        api.MapGet("/link-card/image", async (string? url, ILinkCards cards, CancellationToken cancellationToken) =>
        {
            var (bytes, contentType) = await cards.FetchAsync(Link(url), cancellationToken);
            return contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? Results.Bytes(bytes, contentType)
                : Problem("That address isn't a picture.", StatusCodes.Status400BadRequest);
        }).RequireAuthorization(WritePolicy);

        return app;
    }

    private static IResult Problem(string message, int status) => Results.Json(new { error = message }, statusCode: status);

    private static Channel Channel(Scorer scorer, string? given) =>
        scorer.Channels.GetValueOrDefault((given ?? "").Trim()) ?? throw new CheckProblem("channel is the key of one of the channels.");

    /// <summary>Who marked: the signed-in person, by their Entra object ID. Never a name.</summary>
    private static string Viewer(HttpContext http) =>
        (http.User.FindFirst("oid") ?? http.User.FindFirst("sub"))?.Value is { Length: > 0 and <= 64 } id ? $"entra:{id}" : "desk";

    private static string PostUri(string? given) =>
        given is { Length: > 0 and <= MaxPostUri } uri && uri.Split('/') is ["at:", "", var did, "app.bsky.feed.post", { Length: > 0 }]
        && did.StartsWith("did:", StringComparison.Ordinal)
            ? uri
            : throw new CheckProblem("post is a post's address on the network, at://did/app.bsky.feed.post/key.");

    private static string Did(string? given) =>
        given is { Length: > 4 and <= 256 } did && did.StartsWith("did:", StringComparison.Ordinal) && !did.Any(char.IsWhiteSpace)
            ? did
            : throw new CheckProblem("did is an account's DID.");

    private static string Link(string? given) =>
        Uri.TryCreate(given, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps
            ? link.ToString()
            : throw new CheckProblem("url is an https address.");
}

public sealed record MarkRequest(string? Channel, string? Post, string? Mark);

public sealed record ChannelRequest(
    string? Channel, string? Name, string[]? Belongs, string[]? DoesNotBelong, float? Line, float? MinCloseness);
