using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Social.Mcp;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Listening;

/// <summary>The follow list and the state of the feed. These read, and change nothing.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read)]
public sealed class ListeningReadTools(
    IListeningStore store, Feed feed, FeedViewers viewers, ListeningStatus status,
    IOptions<ListeningOptions> options, TimeProvider time)
{
    [McpServerTool(
        Name = "follow_list", Title = "The follow list",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The Bluesky accounts whose posts make up the Euthyna Feed. The list is kept privately in this service: it " +
        "is not who our account follows on Bluesky, and nobody on Bluesky can see it.")]
    public Task<FollowListResult> FollowListAsync(CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var follows = await store.FollowsAsync(cancellationToken);
            return new FollowListResult(
                [.. follows.Select(ListeningTools.View)], follows.Count,
                follows.Count == 0
                    ? "The list is empty, so the feed is too. add_to_follow_list adds accounts."
                    : "add_to_follow_list and remove_from_follow_list change the list.");
        });

    [McpServerTool(
        Name = "feed_status", Title = "The feed's status",
        ReadOnly = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Whether the Euthyna Feed is working: whether the service is reading Bluesky's stream and how far behind " +
        "it is, when the archive of posts was last written, how many accounts are followed and posts are on the " +
        "feed, whether the feed is published on Bluesky and points at this service, and how many signals the " +
        "Bluesky app has reported from its viewers, by event: requestMore and requestLess are \"Show more like " +
        "this\" and \"Show less like this\", and the rest are posts seen, opened, liked, reposted, replied to, " +
        "quoted and shared.")]
    public Task<FeedStatusResult> FeedStatusAsync(CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var now = time.GetUtcNow();
            var follows = await store.FollowsAsync(cancellationToken);
            var entries = await store.CountAsync(cancellationToken);
            var published = await feed.PublishedAsync(cancellationToken);
            double? behind = status.LastEventUs > 0
                ? Math.Max(0, Math.Round((now - DateTimeOffset.FromUnixTimeMilliseconds(status.LastEventUs / 1000)).TotalSeconds))
                : null;
            var reader = new ReaderStatus(
                options.Value.Enabled, status.Connected, status.Host, behind, status.Posts, status.Trouble);
            var archive = new ArchiveStatus(
                options.Value.ArchiveContainer is not null, status.Files, status.FileBytes, status.LastFile,
                status.LastFileUs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(status.LastFileUs / 1000) : null);
            var record = new FeedRecordStatus(
                feed.Url, feed.Uri, published is not null, published?.Name, published?.Description, published?.ServiceDid,
                published?.Online ?? false, published?.TakesSignals ?? false);
            var signals = await store.SignalCountsAsync(cancellationToken);
            return new FeedStatusResult(
                reader, archive, record, follows.Count, entries, viewers.Allowed.Count,
                new SignalCounts(signals.Values.Sum(), new SortedDictionary<string, long>(signals.ToDictionary(), StringComparer.Ordinal)),
                (reader, record) switch
            {
                ({ Enabled: false }, _) => "Reading the stream is switched off in this copy of the service.",
                ({ Connected: false }, _) => "The service isn't connected to Bluesky's stream right now. It reconnects on its own; if this lasts, tell the person you're working with.",
                (_, { Published: false }) => "The feed isn't published on Bluesky yet. publish_feed does that, once the person you're working with has agreed its name and description.",
                _ when viewers.Allowed.Count == 0 => "The feed is published, but no viewer is set, so it shows nobody any posts.",
                _ when follows.Count == 0 => "The follow list is empty, so the feed is too. add_to_follow_list adds accounts.",
                (_, { TakesSignals: false }) =>
                    "The feed is being kept up to date, but its record was published before the service took viewers' " +
                    "signals, so the Bluesky app doesn't offer \"Show more like this\" and \"Show less like this\" on it " +
                    "and reports nothing viewers do. publish_feed with the name and description given here turns that " +
                    "on: ask the person you're working with first.",
                _ => "The feed is being kept up to date.",
            });
        });
}

/// <summary>Changing the follow list, and publishing the feed.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.PostsWrite)]
public sealed class ListeningWriteTools(
    IListeningStore store, Listener listener, Feed feed, Bluesky bluesky, IHttpContextAccessor http, TimeProvider time)
{
    private const int MostAtOnce = 100;

    [McpServerTool(
        Name = "add_to_follow_list", Title = "Add to the follow list",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Adds Bluesky accounts to the follow list, so their posts appear on the Euthyna Feed from now on: their " +
        "posts, their reposts, and their replies to themselves and to other accounts on the list. Nothing is " +
        "followed on Bluesky and the accounts aren't told. Posts from before an account was added don't appear.")]
    public Task<FollowChangeResult> AddAsync(
        [Description("The accounts, up to 100: each a handle like example.bsky.social, with or without @, a bsky.app profile URL, or a DID.")]
        string[] accounts,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var asked = ListeningTools.Asked(accounts, MostAtOnce);
            var found = new List<Followed>();
            var missing = new List<string>();
            foreach (var batch in asked.Chunk(25))
            {
                var answer = await bluesky.ReadAsync(
                    "app.bsky.actor.getProfiles?" + string.Join('&', batch.Select(a => "actors=" + Uri.EscapeDataString(a))),
                    cancellationToken, missingIsAnAnswer: true);
                var profiles = answer.Ok && answer.Body?["profiles"] is System.Text.Json.Nodes.JsonArray all ? all.ToList() : [];
                if (!answer.Ok)
                {
                    // One name Bluesky can't read fails the whole batch, so ask one at a time.
                    foreach (var one in batch)
                    {
                        var single = await bluesky.ReadAsync(
                            $"app.bsky.actor.getProfile?actor={Uri.EscapeDataString(one)}", cancellationToken, missingIsAnAnswer: true);
                        if (single.Ok && single.Body is not null)
                        {
                            profiles.Add(single.Body);
                        }
                    }
                }
                foreach (var one in batch)
                {
                    var profile = profiles.FirstOrDefault(p =>
                        string.Equals(p.Text("did"), one, StringComparison.Ordinal)
                        || string.Equals(p.Text("handle"), one, StringComparison.OrdinalIgnoreCase));
                    if (profile?.Text("did") is { } did && profile.Text("handle") is { } handle)
                    {
                        found.Add(new Followed(did, handle, PostingTools.Given(profile.Text("displayName")), time.GetUtcNow()));
                    }
                    else
                    {
                        missing.Add(one);
                    }
                }
            }
            var unique = found.DistinctBy(f => f.Did).ToList();
            var added = await store.FollowAsync(unique, cancellationToken);
            await listener.RefreshAsync(cancellationToken);
            var already = unique.Where(f => added.All(a => a.Did != f.Did)).ToList();
            return new FollowChangeResult(
                [.. added.Select(ListeningTools.View)], [.. already.Select(f => "@" + f.Handle)], missing,
                (await store.FollowsAsync(cancellationToken)).Count,
                missing.Count > 0
                    ? "Bluesky has no account by the names under notFound: check their spelling with the person you're working with. The rest are on the list."
                    : "Their posts appear on the feed from now on.");
        });

    [McpServerTool(
        Name = "remove_from_follow_list", Title = "Remove from the follow list",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Takes Bluesky accounts off the follow list. Their posts and reposts come off the Euthyna Feed at once.")]
    public Task<FollowChangeResult> RemoveAsync(
        [Description("The accounts, up to 100: each a handle, a bsky.app profile URL, or a DID, as follow_list gives them.")]
        string[] accounts,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var asked = ListeningTools.Asked(accounts, MostAtOnce);
            var follows = await store.FollowsAsync(cancellationToken);
            var matched = new List<Followed>();
            var missing = new List<string>();
            foreach (var one in asked)
            {
                var match = follows.FirstOrDefault(f =>
                    f.Did == one || string.Equals(f.Handle, one, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    missing.Add(one);
                }
                else
                {
                    matched.Add(match);
                }
            }
            await store.UnfollowAsync([.. matched.Select(m => m.Did).Distinct()], cancellationToken);
            await listener.RefreshAsync(cancellationToken);
            return new FollowChangeResult(
                [.. matched.DistinctBy(m => m.Did).Select(ListeningTools.View)], [], missing,
                (await store.FollowsAsync(cancellationToken)).Count,
                missing.Count > 0
                    ? "The names under notFound weren't on the list. follow_list shows who is."
                    : "They are off the list, and their posts are off the feed.");
        });

    [McpServerTool(
        Name = "publish_feed", Title = "Publish the feed",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Publishes the Euthyna Feed on our Bluesky account, or changes its name and description. This is public: " +
        "the feed's name and description show on our profile to anyone, even though its posts show only to the " +
        "viewers the service is set up for. Publishing also tells Bluesky's app that the service takes viewers' " +
        "signals, so the app offers \"Show more like this\" and \"Show less like this\" on the feed's posts and " +
        "reports what viewers do with them. Call " +
        "it only with a name and description the person you're working with has said yes to.")]
    public Task<PublishResult> PublishAsync(
        [Description("The feed's name as Bluesky shows it, up to 24 characters.")] string name,
        [Description("What the feed is, in a sentence or two, up to 300 characters.")] string description,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            name = PostingTools.Given(name) ?? throw new CheckProblem("The feed needs a name.");
            description = PostingTools.Given(description) ?? throw new CheckProblem("The feed needs a description.");
            if (new StringInfo(name).LengthInTextElements > 24)
            {
                throw new CheckProblem("Bluesky takes a feed name of up to 24 characters.");
            }
            if (new StringInfo(description).LengthInTextElements > 300)
            {
                throw new CheckProblem("Bluesky takes a feed description of up to 300 characters.");
            }
            var host = http.HttpContext?.Request.Host.Host
                ?? throw new CheckProblem("The service couldn't tell its own address, so the feed wasn't published.");
            await feed.PublishAsync(host, name, description, cancellationToken);
            return new PublishResult(
                feed.Url!, feed.Uri!, name, description,
                "The feed is published. Give the person you're working with its url: they open it in the Bluesky " +
                "app and pin it. feed_status says whether Bluesky can reach it.");
        });
}

public static class ListeningTools
{
    internal static FollowedView View(Followed followed) => new(
        "@" + followed.Handle, followed.Name, $"https://bsky.app/profile/{followed.Handle}", followed.Did, followed.AddedAt);

    /// <summary>The accounts as asked for, each brought to a bare handle or a DID.</summary>
    internal static IReadOnlyList<string> Asked(string[]? accounts, int most)
    {
        var asked = (accounts ?? [])
            .Select(a => a?.Trim() ?? "")
            .Select(a => a.StartsWith("https://bsky.app/profile/", StringComparison.OrdinalIgnoreCase)
                ? a["https://bsky.app/profile/".Length..].Split('/', '?')[0]
                : a)
            .Select(a => a.TrimStart('@'))
            .Select(a => a.StartsWith("did:", StringComparison.Ordinal) ? a : a.ToLowerInvariant())
            .Where(a => a.Length > 0).Distinct().ToList();
        if (asked.Count == 0)
        {
            throw new CheckProblem("Name at least one account.");
        }
        if (asked.Count > most)
        {
            throw new CheckProblem($"That is {asked.Count} accounts. Send up to {most} in a call.");
        }
        return asked;
    }

    /// <summary>Runs a tool, and puts what went wrong in words an agent can act on.</summary>
    internal static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (CheckProblem problem)
        {
            throw new McpException(problem.Message);
        }
        catch (Exception e) when (e is PlatformRefused or SignInFailed)
        {
            throw new McpException($"{e.Message} Nothing was changed.");
        }
        catch (PlatformBusy e)
        {
            throw new McpException($"{e.Message} Nothing was changed. Try again in a minute.");
        }
        catch (Exception e) when (e is DbException or Azure.Identity.AuthenticationFailedException or TimeoutException)
        {
            throw new McpException("The service's database didn't answer, so nothing was read or changed. Try again in a minute.");
        }
    }
}

public sealed record FollowedView(string Handle, string? Name, string Url, string Did, DateTimeOffset AddedAt);

public sealed record FollowListResult(IReadOnlyList<FollowedView> Accounts, int Count, string Next);

/// <param name="Accounts">The accounts added, or removed.</param>
public sealed record FollowChangeResult(
    IReadOnlyList<FollowedView> Accounts, IReadOnlyList<string> AlreadyThere, IReadOnlyList<string> NotFound, int Count, string Next);

public sealed record PublishResult(string Url, string Uri, string Name, string Description, string Next);

/// <param name="SecondsBehind">How old the last event read is. Null until one has been read.</param>
/// <param name="Posts">Posts read since the service started.</param>
/// <param name="Trouble">The kind of fault that last stopped the reader, if it hasn't read since.</param>
public sealed record ReaderStatus(bool Enabled, bool Connected, string? Host, double? SecondsBehind, long Posts, string? Trouble);

/// <param name="Files">Files written since the service started, and their size.</param>
/// <param name="Through">The time of the last post in storage.</param>
public sealed record ArchiveStatus(bool Kept, long Files, long Bytes, string? LastFile, DateTimeOffset? Through);

/// <param name="ServiceDid">The service the published record points at.</param>
/// <param name="Online">Whether Bluesky reached that service when it last looked.</param>
/// <param name="TakesSignals">Whether the app offers "Show more like this" and "Show less like this" on the feed.</param>
public sealed record FeedRecordStatus(
    string? Url, string? Uri, bool Published, string? Name, string? Description, string? ServiceDid, bool Online, bool TakesSignals);

/// <summary>The signals kept from the feed's viewers: how many in all, and by Bluesky's name for the event.</summary>
public sealed record SignalCounts(long Total, IReadOnlyDictionary<string, long> ByEvent);

public sealed record FeedStatusResult(
    ReaderStatus Reader, ArchiveStatus Archive, FeedRecordStatus Feed, int Followed, long PostsOnFeed, int Viewers,
    SignalCounts Signals, string Next);
