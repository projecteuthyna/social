using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Listening;
using Social.Mcp;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Desk;

/// <summary>The Social Desk's settings, under <c>Desk</c>.</summary>
public sealed class DeskOptions
{
    /// <summary>How far from the line, either side, a post's score still counts as borderline.</summary>
    public float BorderlineMargin { get; set; } = 0.03f;
}

/// <summary>
/// What the Social Desk's pages ask the service for: the feed's posts as
/// pointers with their scores and marks, why a post scored as it did, marking
/// a post, and the follow list. A post's words never pass through here: the
/// browser reads each post from Bluesky. Everything public a person does on
/// Bluesky from the desk goes from their browser to Bluesky, not through the
/// service.
/// </summary>
public static class DeskApi
{
    /// <summary>Reading: any holder of <see cref="McpRoles.Read"/>.</summary>
    public const string ReadPolicy = "DeskRead";

    /// <summary>Marking posts and changing the follow list: the role the tools that do the same ask for.</summary>
    public const string WritePolicy = "DeskWrite";

    private const int MaxPostUri = 512;

    public static IServiceCollection AddDesk(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DeskOptions>(configuration.GetSection("Desk"));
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

        api.MapGet("/feed", async (
            string? view, bool? unmarked, string? cursor, int? limit,
            IListeningStore store, Scorer scorer, IOptions<DeskOptions> options, CancellationToken cancellationToken) =>
        {
            var which = (view ?? "euthyna").Trim().ToLowerInvariant() switch
            {
                "euthyna" => DeskView.Kept,
                "not" => DeskView.LeftOut,
                "borderline" => DeskView.Borderline,
                _ => throw new CheckProblem("view is \"euthyna\", \"not\" or \"borderline\"."),
            };
            long? beforeUs = null, beforeId = null;
            if (!string.IsNullOrEmpty(cursor))
            {
                if (cursor.Split(':') is [var us, var id] && long.TryParse(us, out var atUs) && long.TryParse(id, out var entryId))
                {
                    (beforeUs, beforeId) = (atUs, entryId);
                }
                else
                {
                    throw new CheckProblem("The cursor isn't one this service gave.");
                }
            }
            // Read now, so a mark just made is among the examples the agreement counts.
            await scorer.RefreshAsync(cancellationToken);
            var (line, margin) = (scorer.Line, options.Value.BorderlineMargin);
            var size = Math.Clamp(limit ?? 25, 1, 50);
            var page = await store.DeskPageAsync(which, line, margin, unmarked ?? false, size, beforeUs, beforeId, cancellationToken);
            var uris = page.Select(e => e.PostUri).ToList();
            var scores = (await store.ScoresAsync(uris, cancellationToken)).ToDictionary(s => s.PostUri, StringComparer.Ordinal);
            var marks = await store.MarksAsync(uris, cancellationToken);
            var follows = (await store.FollowsAsync(cancellationToken)).ToDictionary(f => f.Did, StringComparer.Ordinal);
            var counts = await store.DeskCountsAsync(line, margin, cancellationToken);
            var agreement = scorer.Agreement();
            return Results.Json(new
            {
                posts = page.Select(e =>
                {
                    var score = scores.GetValueOrDefault(e.PostUri);
                    var by = follows.GetValueOrDefault(e.ActorDid);
                    return new
                    {
                        post = e.PostUri,
                        by = new { did = e.ActorDid, handle = by?.Handle, name = by?.Name, kind = by?.Kind ?? AccountKinds.Other },
                        repost = e.RepostUri,
                        at = DateTimeOffset.FromUnixTimeMilliseconds(e.AtUs / 1000),
                        score = score?.Score is { } scored ? Math.Round(scored, 3) : (double?)null,
                        verdict = Verdict(score, by?.Kind ?? AccountKinds.Other, line),
                        mark = Mark(marks.GetValueOrDefault(e.PostUri)),
                    };
                }),
                cursor = page.Count == size ? $"{page[^1].AtUs}:{page[^1].Id}" : null,
                line = Math.Round(line, 3),
                margin = Math.Round(margin, 3),
                scoring = scorer.Ready,
                counts = new { euthyna = counts.Kept, not = counts.LeftOut, borderline = counts.Borderline },
                agreement = new { agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept },
            });
        }).RequireAuthorization(ReadPolicy);

        api.MapGet("/why", async (string? post, IListeningStore store, Scorer scorer, CancellationToken cancellationToken) =>
        {
            var uri = PostUri(post);
            await scorer.RefreshAsync(cancellationToken);
            var score = (await store.ScoresAsync([uri], cancellationToken)).FirstOrDefault();
            if (!scorer.Ready || scorer.Topic is null || score?.Vector is not { } vector)
            {
                return Results.Json(new { scored = false, line = Math.Round(scorer.Line, 3), belongs = Array.Empty<object>(), doesNotBelong = Array.Empty<object>() });
            }
            // The examples as they stand now, never counting the post's own mark.
            var verdict = scorer.Judge(vector, uri);
            var marked = scorer.Examples.ToDictionary(e => e.PostUri, e => e.At, StringComparer.Ordinal);
            object Near(Near near) => new
            {
                post = near.PostUri,
                topicLine = near.TopicLine,
                similarity = Math.Round(near.Similarity, 3),
                markedAt = near.PostUri is { } example && marked.TryGetValue(example, out var at) ? at : (DateTimeOffset?)null,
            };
            return Results.Json(new
            {
                scored = true,
                score = score.Score is { } given ? Math.Round(given, 3) : (double?)null,
                now = Math.Round(verdict.Score, 3),
                line = Math.Round(scorer.Line, 3),
                belongs = verdict.More.Select(Near),
                doesNotBelong = verdict.Less.Select(Near),
            });
        }).RequireAuthorization(ReadPolicy);

        api.MapPost("/marks", async (
            MarkRequest request, HttpContext http, IListeningStore store, Scorer scorer, TimeProvider time, CancellationToken cancellationToken) =>
        {
            var uri = PostUri(request.Post);
            var named = (request.Mark ?? "").Trim().ToLowerInvariant() switch
            {
                "more" => ListeningSignals.More,
                "less" => ListeningSignals.Less,
                "none" => ListeningSignals.Cleared,
                _ => throw new CheckProblem("mark is \"more\", \"less\" or \"none\"."),
            };
            await store.SignalAsync([new FeedSignal(Viewer(http), uri, named, "desk", time.GetUtcNow())], cancellationToken);
            await scorer.RefreshAsync(cancellationToken);
            var agreement = scorer.Agreement();
            return Results.Json(new
            {
                post = uri,
                mark = Mark(named),
                agreement = new { agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept },
            });
        }).RequireAuthorization(WritePolicy);

        api.MapGet("/account", async (string? did, IListeningStore store, CancellationToken cancellationToken) =>
        {
            var followed = (await store.FollowsAsync(cancellationToken)).FirstOrDefault(f => f.Did == Did(did));
            return Results.Json(View(followed));
        }).RequireAuthorization(ReadPolicy);

        api.MapPut("/follows", async (
            FollowRequest request, IListeningStore store, Listener listener, Bluesky bluesky, TimeProvider time, CancellationToken cancellationToken) =>
        {
            var did = Did(request.Did);
            var kind = Kind(request.Kind ?? AccountKinds.Other);
            var follows = await store.FollowsAsync(cancellationToken);
            if (follows.FirstOrDefault(f => f.Did == did) is { } already)
            {
                // On the list already: the kind is what changes, and only when one was given.
                if (request.Kind is not null && already.Kind != kind)
                {
                    already = (await store.SetKindAsync([did], kind, cancellationToken)).FirstOrDefault() ?? already;
                }
                return Results.Json(View(already));
            }
            // The handle and name are Bluesky's, not the browser's.
            var answer = await bluesky.ReadAsync($"app.bsky.actor.getProfile?actor={Uri.EscapeDataString(did)}", cancellationToken, missingIsAnAnswer: true);
            if (!answer.Ok || answer.Body.Text("did") != did || answer.Body.Text("handle") is not { } handle)
            {
                throw new CheckProblem("Bluesky has no account by that DID, so nothing was added.");
            }
            var added = new Followed(did, handle, PostingTools.Given(answer.Body.Text("displayName")), time.GetUtcNow(), kind);
            await store.FollowAsync([added], cancellationToken);
            await listener.RefreshAsync(cancellationToken);
            return Results.Json(View(added));
        }).RequireAuthorization(WritePolicy);

        api.MapDelete("/follows", async (string? did, IListeningStore store, Listener listener, CancellationToken cancellationToken) =>
        {
            await store.UnfollowAsync([Did(did)], cancellationToken);
            await listener.RefreshAsync(cancellationToken);
            return Results.Json(View(null));
        }).RequireAuthorization(WritePolicy);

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

    private static string Verdict(PostScore? score, string kind, float line) => score switch
    {
        null => "waiting",
        { Score: null } => "nothing to score",
        _ when !AccountKinds.Scored(kind) => "always kept",
        { Score: var s } when s < line => "left out",
        _ => "kept",
    };

    private static string? Mark(string? signal) => signal switch
    {
        ListeningSignals.More => "more",
        ListeningSignals.Less => "less",
        _ => null,
    };

    private static object View(Followed? followed) => new
    {
        followed = followed is not null,
        did = followed?.Did,
        handle = followed?.Handle,
        name = followed?.Name,
        kind = followed?.Kind,
        addedAt = followed?.AddedAt,
        kinds = AccountKinds.All,
    };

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

    private static string Kind(string given) =>
        given.Trim().ToLowerInvariant() is var kind && AccountKinds.All.Contains(kind)
            ? kind
            : throw new CheckProblem("kind is \"member\", \"committee\", \"news\", \"organisation\" or \"other\".");

    private static string Link(string? given) =>
        Uri.TryCreate(given, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps
            ? link.ToString()
            : throw new CheckProblem("url is an https address.");
}

public sealed record MarkRequest(string? Post, string? Mark);

public sealed record FollowRequest(string? Did, string? Kind);
