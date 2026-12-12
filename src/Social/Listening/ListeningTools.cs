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
    IListeningStore store, Feed feed, FeedViewers viewers, ListeningStatus status, Scorer scorer,
    IOptions<ListeningOptions> options, TimeProvider time)
{
    [McpServerTool(
        Name = "follow_list", Title = "The follow list",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The Bluesky accounts whose posts make up the Euthyna Feed, each with its kind. The list is kept privately " +
        "in this service: it is not who our account follows on Bluesky, and nobody on Bluesky can see it. An " +
        "account's kind says why it is followed: a member of Congress and a committee are on the feed for who they " +
        "are, so the scoring never leaves their posts out (scored is false); news, organisation and other accounts " +
        "are there for what their posts say, so the scoring applies to them. set_account_kind changes a kind.")]
    public Task<FollowListResult> FollowListAsync(CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var follows = await store.FollowsAsync(cancellationToken);
            return new FollowListResult(
                [.. follows.Select(ListeningTools.View)], follows.Count,
                new SortedDictionary<string, int>(follows.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.Count()), StringComparer.Ordinal),
                follows.Count == 0
                    ? "The list is empty, so the feed is too. add_to_follow_list adds accounts."
                    : "add_to_follow_list and remove_from_follow_list change the list, and set_account_kind an account's kind.");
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
        "quoted and shared. Under scoring: how many of the feed's posts have been scored for whether they belong " +
        "and how many the scoring would leave out, what the feed is for in words (set_feed_topic changes it), how " +
        "many posts viewers' signals have made examples, and how often the scoring agrees with those viewers. " +
        "scoring.filtering says whether the feed leaves those posts out (\"on\") or shows every post (\"off\"); " +
        "set_feed_filtering switches it. Either way they are shown on a second feed, Euthyna Not, reported under notFeed.")]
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
            var notPublished = await feed.PublishedAsync(cancellationToken, not: true);
            var notRecord = new FeedRecordStatus(
                feed.NotUrl, feed.NotUri, notPublished is not null, notPublished?.Name, notPublished?.Description, notPublished?.ServiceDid,
                notPublished?.Online ?? false, notPublished?.TakesSignals ?? false);
            var scoring = await ListeningTools.ScoringAsync(scorer, store, cancellationToken);
            return new FeedStatusResult(
                reader, archive, record, follows.Count, entries, viewers.Allowed.Count,
                new SignalCounts(signals.Values.Sum(), new SortedDictionary<string, long>(signals.ToDictionary(), StringComparer.Ordinal)),
                notRecord, scoring,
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
                _ when !scoring.Ready => "The feed is being kept up to date. This copy of the service has no embedding model, so posts aren't scored.",
                _ when !notRecord.Published =>
                    "The feed is being kept up to date and its posts are being scored. Euthyna Not, the feed of the posts " +
                    "the scoring would leave out, isn't published yet: publish_feed with feed \"not\" does that, once the " +
                    "person you're working with has agreed its name and description. scored_posts lists the same posts here.",
                _ when scoring.Filtering == "on" =>
                    "The feed is being kept up to date and leaves out the posts scored under the line. scored_posts lists them, and why.",
                _ => "The feed is being kept up to date and its posts are being scored. scored_posts lists what the scoring would leave out, and why.",
            });
        });

    [McpServerTool(
        Name = "scored_posts", Title = "What the scoring makes of the feed's posts",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The feed's newest posts with their scores, and for each the examples it was closest to. A post's score is " +
        "how close its words are to the nearest examples of what belongs on the feed, less how close they are to " +
        "the nearest examples of what doesn't; under the line (feed_status gives it) the scoring would leave the " +
        "post out. An example is a line of the feed's topic or a post a viewer marked, so the closest examples are " +
        "the reason for a score. The feed leaves those posts out only while filtering is on (feed_status says, and " +
        "set_feed_filtering switches it): use this to see what is or would be left out, and to judge with the " +
        "person you're working with whether the scoring is good enough. A post's url opens " +
        "it on Bluesky; this tool doesn't return its words.")]
    public Task<ScoredPostsResult> ScoredPostsAsync(
        [Description("Which posts: \"left_out\" (the default) for the ones the scoring would leave out, \"kept\" for the ones it would keep, or \"all\" for both and the ones not scored.")]
        string? which = null,
        [Description("How many, newest first: 20 unless given, 50 at most.")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            if (!scorer.Ready)
            {
                throw new CheckProblem("This copy of the service has no embedding model, so no post has a score.");
            }
            // Read now, so a mark a viewer has just made is among the examples shown.
            await scorer.RefreshAsync(cancellationToken);
            var line = scorer.Line;
            var (below, atLeast) = (which ?? "left_out").Trim().ToLowerInvariant() switch
            {
                "left_out" => ((float?)line, (float?)null),
                "kept" => (null, line),
                "all" => (null, null),
                _ => throw new CheckProblem("which is \"left_out\", \"kept\" or \"all\"."),
            };
            var page = await store.PageAsync(Math.Clamp(limit ?? 20, 1, 50), null, null, cancellationToken, below, atLeast);
            var scores = (await store.ScoresAsync([.. page.Select(e => e.PostUri)], cancellationToken)).ToDictionary(s => s.PostUri, StringComparer.Ordinal);
            var follows = await store.FollowsAsync(cancellationToken);
            var handles = follows.ToDictionary(f => f.Did, f => "@" + f.Handle, StringComparer.Ordinal);
            var kinds = follows.ToDictionary(f => f.Did, f => f.Kind, StringComparer.Ordinal);
            var posts = page.Select(e =>
            {
                var score = scores.GetValueOrDefault(e.PostUri);
                var verdict = score?.Vector is { } vector ? scorer.Judge(vector, e.PostUri) : null;
                return new ScoredPost(
                    ListeningTools.PostUrl(e.PostUri), handles.GetValueOrDefault(e.ActorDid, e.ActorDid), e.RepostUri is not null,
                    DateTimeOffset.FromUnixTimeMilliseconds(e.AtUs / 1000),
                    score?.Score is { } scored ? Math.Round(scored, 3) : null,
                    score switch
                    {
                        null => "waiting",
                        { Score: null } => "nothing to score",
                        _ when !AccountKinds.Scored(kinds.GetValueOrDefault(e.ActorDid, AccountKinds.Other)) => "always in",
                        { Score: var s } when s < line => "left out",
                        _ => "kept",
                    },
                    [.. (verdict?.More ?? []).Select(ListeningTools.View)], [.. (verdict?.Less ?? []).Select(ListeningTools.View)]);
            }).ToList();
            return new ScoredPostsResult(
                posts, Math.Round(line, 3),
                "closestBelonging and closestNotBelonging are the examples each score came from, as they stand now: a " +
                "topic line in words, or a post a viewer marked. A viewer changes the examples with \"Show more like " +
                "this\" and \"Show less like this\" in the Bluesky app; set_feed_topic changes the topic's lines.");
        });
}

/// <summary>Changing the follow list, and publishing the feed.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.PostsWrite)]
public sealed class ListeningWriteTools(
    IListeningStore store, Listener listener, Feed euthyna, Scorer scorer, Bluesky bluesky, IHttpContextAccessor http, TimeProvider time)
{
    private const int MostAtOnce = 100;

    [McpServerTool(
        Name = "add_to_follow_list", Title = "Add to the follow list",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Adds Bluesky accounts to the follow list, so their posts appear on the Euthyna Feed from now on: their " +
        "posts, their reposts, and their replies to themselves and to other accounts on the list. Nothing is " +
        "followed on Bluesky and the accounts aren't told. Posts from before an account was added don't appear. " +
        "Give the accounts' kind, which says whether the scoring applies to them: follow_list explains the kinds.")]
    public Task<FollowChangeResult> AddAsync(
        [Description("The accounts, up to 100: each a handle like example.bsky.social, with or without @, a bsky.app profile URL, or a DID.")]
        string[] accounts,
        [Description(
            "What kind of account these are: \"member\" (a sitting member of Congress), \"committee\" (a committee or party " +
            "caucus of Congress), \"news\", \"organisation\" or \"other\". \"other\" unless given. An account already on the " +
            "list keeps the kind it has.")]
        string? kind = null,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var asked = ListeningTools.Asked(accounts, MostAtOnce);
            var kindGiven = ListeningTools.Kind(kind ?? AccountKinds.Other);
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
                        found.Add(new Followed(did, handle, PostingTools.Given(profile.Text("displayName")), time.GetUtcNow(), kindGiven));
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
        Name = "set_account_kind", Title = "Set the kind of followed accounts",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Says what kind of account some accounts on the follow list are, which decides whether the scoring applies " +
        "to them. A \"member\" (a sitting member of Congress) and a \"committee\" (a committee or party caucus of " +
        "Congress) are followed for who they are: their posts are never left out, whatever they score. \"news\", " +
        "\"organisation\" and \"other\" accounts are followed for what their posts say: the scoring applies. The " +
        "change takes effect at once, for posts already on the feed too.")]
    public Task<FollowChangeResult> SetKindAsync(
        [Description("The accounts, up to 100: each a handle, a bsky.app profile URL, or a DID, as follow_list gives them.")]
        string[] accounts,
        [Description("\"member\", \"committee\", \"news\", \"organisation\" or \"other\".")] string kind,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var asked = ListeningTools.Asked(accounts, MostAtOnce);
            var kindGiven = ListeningTools.Kind(kind);
            var follows = await store.FollowsAsync(cancellationToken);
            var matched = asked
                .Select(one => follows.FirstOrDefault(f => f.Did == one || string.Equals(f.Handle, one, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var missing = asked.Where((_, i) => matched[i] is null).ToList();
            var changed = await store.SetKindAsync([.. matched.Where(m => m is not null).Select(m => m!.Did).Distinct()], kindGiven, cancellationToken);
            return new FollowChangeResult(
                [.. changed.OrderBy(c => c.Handle, StringComparer.OrdinalIgnoreCase).Select(ListeningTools.View)], [], missing, follows.Count,
                missing.Count > 0
                    ? "The names under notFound aren't on the list, so they have no kind. follow_list shows who is. The rest are set."
                    : AccountKinds.Scored(kindGiven)
                        ? "They are set. The scoring applies to their posts."
                        : "They are set. Their posts are always on the feed, whatever they score.");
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
        "Publishes a feed on our Bluesky account, or changes its name and description: the Euthyna Feed, or with " +
        "feed \"not\" the second feed, Euthyna Not, which shows the posts the scoring would leave out of the first " +
        "so a person can see them and correct the scoring with \"Show more like this\". This is public: " +
        "the feed's name and description show on our profile to anyone, even though its posts show only to the " +
        "viewers the service is set up for. Publishing also tells Bluesky's app that the service takes viewers' " +
        "signals, so the app offers \"Show more like this\" and \"Show less like this\" on the feed's posts and " +
        "reports what viewers do with them. Call " +
        "it only with a name and description the person you're working with has said yes to.")]
    public Task<PublishResult> PublishAsync(
        [Description("The feed's name as Bluesky shows it, up to 24 characters.")] string name,
        [Description("What the feed is, in a sentence or two, up to 300 characters.")] string description,
        [Description("Which feed: \"main\" (the default) for the Euthyna Feed, or \"not\" for Euthyna Not.")] string? feed = null,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var not = (feed ?? "main").Trim().ToLowerInvariant() switch
            {
                "main" => false,
                "not" => true,
                _ => throw new CheckProblem("feed is \"main\" or \"not\"."),
            };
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
            await euthyna.PublishAsync(host, name, description, cancellationToken, not);
            return new PublishResult(
                (not ? euthyna.NotUrl : euthyna.Url)!, (not ? euthyna.NotUri : euthyna.Uri)!, name, description,
                "The feed is published. Give the person you're working with its url: they open it in the Bluesky " +
                "app and pin it. feed_status says whether Bluesky can reach it.");
        });

    [McpServerTool(
        Name = "set_feed_topic", Title = "Set what the feed is for",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Sets what the Euthyna Feed is for, in plain sentences: some describing what belongs on it and some " +
        "describing what doesn't. The scoring reads each post against these lines and against the posts viewers " +
        "have marked, so the lines matter most while there are few marked posts. Write each line as what a thing " +
        "is, such as \"Sports: games, scores, teams and players\", never as what it isn't: to the scoring, " +
        "\"nothing to do with Congress\" is a sentence about Congress. Both lists replace what was there; " +
        "feed_status gives the lists as they stand. Posts already scored are scored again within a few minutes. " +
        "Change it when the person you're working with asks.")]
    public Task<TopicResult> SetTopicAsync(
        [Description("What belongs on the feed: 1 to 12 sentences, each up to 300 characters.")] string[] belongs,
        [Description("What doesn't belong: 1 to 12 sentences, each up to 300 characters.")] string[] doesNotBelong,
        [Description(
            "The line a score is read against, between -1 and 1: a post scored under it would be left out. 0 unless " +
            "given before; higher leaves more out. Leave it out to keep the line as it is.")]
        double? line = null,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var more = ListeningTools.Lines(belongs, "belongs");
            var less = ListeningTools.Lines(doesNotBelong, "doesNotBelong");
            if (line is < -1 or > 1 || line is { } given && double.IsNaN(given))
            {
                throw new CheckProblem("The line is a number between -1 and 1.");
            }
            var topic = await scorer.SetTopicAsync(more, less, (float?)line, cancellationToken);
            return new TopicResult(
                ListeningTools.View(topic), Math.Round(topic.Line, 3),
                "The topic is set, and posts already scored are being scored again. scored_posts shows what the scoring " +
                "would now leave out.");
        });

    [McpServerTool(
        Name = "set_feed_filtering", Title = "Switch the feed's filtering on or off",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Switches filtering on or off. On, the Euthyna Feed leaves out the posts scored under the line, which are " +
        "the posts Euthyna Not shows. Off, every post is on the feed whatever its score. It takes effect at once " +
        "and is undone by switching back; nothing is deleted either way. The posts of members of Congress and " +
        "committees are never left out, and neither is a post that has no score. With filtering on, a viewer's " +
        "\"Show less like this\" on the feed and \"Show more like this\" on Euthyna Not correct the scoring's " +
        "mistakes. Switch it when the person you're working with asks.")]
    public Task<FilteringResult> SetFilteringAsync(
        [Description("True to leave out the posts scored under the line, false to show every post.")] bool on,
        CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            await scorer.SetFilteringAsync(on, cancellationToken);
            var counts = await store.ScoreCountsAsync(scorer.Line, cancellationToken);
            return new FilteringResult(
                on ? "on" : "off", counts.Below,
                on
                    ? "Filtering is on: the feed leaves out the posts scored under the line, and Euthyna Not shows them."
                    : "Filtering is off: every post is on the feed, and Euthyna Not shows the ones the scoring would leave out.");
        });
}

public static class ListeningTools
{
    internal static FollowedView View(Followed followed) => new(
        "@" + followed.Handle, followed.Name, $"https://bsky.app/profile/{followed.Handle}", followed.Did, followed.AddedAt,
        followed.Kind, AccountKinds.Scored(followed.Kind));

    internal static string Kind(string? given) =>
        (given ?? "").Trim().ToLowerInvariant() is var kind && AccountKinds.All.Contains(kind)
            ? kind
            : throw new CheckProblem("kind is \"member\", \"committee\", \"news\", \"organisation\" or \"other\".");

    internal static NearView View(Near near) => new(
        near.PostUri is { } post ? PostUrl(post) : null, near.TopicLine, Math.Round(near.Similarity, 3));

    internal static TopicView View(Topic topic) => new([.. topic.More.Select(l => l.Text)], [.. topic.Less.Select(l => l.Text)]);

    /// <summary>Where a person opens a post, from its address on the network.</summary>
    internal static string PostUrl(string postUri) =>
        postUri.Split('/') is [_, _, var did, _, var key] ? $"https://bsky.app/profile/{did}/post/{key}" : postUri;

    internal static IReadOnlyList<string> Lines(string[]? given, string name)
    {
        var lines = (given ?? []).Select(l => l?.Trim() ?? "").Where(l => l.Length > 0).Distinct().ToList();
        if (lines.Count is 0 or > 12)
        {
            throw new CheckProblem($"{name} takes 1 to 12 sentences.");
        }
        if (lines.Any(l => l.Length > 300))
        {
            throw new CheckProblem($"Each sentence in {name} is up to 300 characters.");
        }
        return lines;
    }

    /// <summary>What the scoring has done and what it goes by.</summary>
    internal static async Task<ScoringStatus> ScoringAsync(Scorer scorer, IListeningStore store, CancellationToken cancellationToken)
    {
        if (!scorer.Ready)
        {
            return new ScoringStatus(false, "off", 0, 0, 0, 0, 0, null, new ExampleCounts(0, 0), new AgreementView(0, 0, 0, 0), false);
        }
        // Read here as well as by the worker, so a signal just given is counted.
        await scorer.RefreshAsync(cancellationToken);
        var counts = await store.ScoreCountsAsync(scorer.Line, cancellationToken);
        var agreement = scorer.Agreement();
        return new ScoringStatus(
            true, scorer.Filtering ? "on" : "off", counts.Waiting, counts.Scored, counts.Below, counts.Unread, Math.Round(scorer.Line, 3),
            scorer.Topic is { } topic ? View(topic) : null,
            new ExampleCounts(scorer.Examples.Count(e => e.More), scorer.Examples.Count(e => !e.More)),
            new AgreementView(agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept),
            scorer.Rescoring);
    }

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

/// <param name="Kind">"member", "committee", "news", "organisation" or "other".</param>
/// <param name="Scored">Whether the scoring applies to the account's posts. False for a member or a committee: their posts are always on the feed.</param>
public sealed record FollowedView(string Handle, string? Name, string Url, string Did, DateTimeOffset AddedAt, string Kind, bool Scored);

/// <param name="ByKind">How many accounts of each kind are on the list.</param>
public sealed record FollowListResult(IReadOnlyList<FollowedView> Accounts, int Count, IReadOnlyDictionary<string, int> ByKind, string Next);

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

/// <summary>What the feed is for: sentences describing what belongs, and what doesn't.</summary>
public sealed record TopicView(IReadOnlyList<string> Belongs, IReadOnlyList<string> DoesNotBelong);

/// <summary>Posts viewers' signals have made examples: of what belongs, and of what doesn't.</summary>
public sealed record ExampleCounts(int Belonging, int NotBelonging);

/// <summary>
/// How the scoring does on the posts viewers have marked, each scored as if its
/// own mark hadn't been given.
/// </summary>
/// <param name="MarkedLess">Posts whose mark says they don't belong: "Show less like this".</param>
/// <param name="LessLeftOut">Of those, the ones the scoring would leave out. The closer to markedLess, the better.</param>
/// <param name="MarkedMore">Posts whose mark says they belong: "Show more like this", or a like, repost, reply, quote or share.</param>
/// <param name="MoreKept">Of those, the ones the scoring would keep. The closer to markedMore, the better.</param>
public sealed record AgreementView(int MarkedLess, int LessLeftOut, int MarkedMore, int MoreKept);

/// <param name="Ready">Whether this copy of the service has the embedding model. Without it nothing is scored.</param>
/// <param name="Filtering">"off": every post is on the feed whatever its score. "on": the feed leaves out the posts counted in wouldLeaveOut.</param>
/// <param name="Waiting">Posts on the feed not scored yet.</param>
/// <param name="Scored">Posts on the feed with a score.</param>
/// <param name="WouldLeaveOut">Of those, the ones scored under the line from accounts the scoring applies to: what Euthyna Not shows.</param>
/// <param name="NothingToScore">Posts with no words to read, or gone from Bluesky.</param>
/// <param name="Rescoring">Whether posts are still being scored again after the topic changed.</param>
public sealed record ScoringStatus(
    bool Ready, string Filtering, long Waiting, long Scored, long WouldLeaveOut, long NothingToScore, double Line,
    TopicView? Topic, ExampleCounts Examples, AgreementView Agreement, bool Rescoring);

/// <param name="NotFeed">Euthyna Not, the feed of the posts the scoring would leave out.</param>
public sealed record FeedStatusResult(
    ReaderStatus Reader, ArchiveStatus Archive, FeedRecordStatus Feed, int Followed, long PostsOnFeed, int Viewers,
    SignalCounts Signals, FeedRecordStatus NotFeed, ScoringStatus Scoring, string Next);

/// <summary>An example a post's score came from: a post a viewer marked, or a line of the topic.</summary>
public sealed record NearView(string? Post, string? TopicLine, double Similarity);

/// <param name="By">The account on the follow list that put the post on the feed.</param>
/// <param name="Reposted">Whether that account reposted it; otherwise it wrote it.</param>
/// <param name="Verdict">
/// "left out", "kept", "always in" for a post an account of a kind the scoring doesn't apply to put on the feed,
/// "waiting" for a post not scored yet, or "nothing to score".
/// </param>
public sealed record ScoredPost(
    string Url, string By, bool Reposted, DateTimeOffset At, double? Score, string Verdict,
    IReadOnlyList<NearView> ClosestBelonging, IReadOnlyList<NearView> ClosestNotBelonging);

public sealed record ScoredPostsResult(IReadOnlyList<ScoredPost> Posts, double Line, string Next);

/// <param name="LeftOut">How many of the feed's posts are scored under the line now.</param>
public sealed record FilteringResult(string Filtering, long LeftOut, string Next);

public sealed record TopicResult(TopicView Topic, double Line, string Next);
