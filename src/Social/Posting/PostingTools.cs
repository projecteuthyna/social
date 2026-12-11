using System.ComponentModel;
using System.Data.Common;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Polly;
using Social.Images;
using Social.Mcp;
using Social.Posting.Platforms;

namespace Social.Posting;

/// <summary>Our accounts, what is waiting to go out, and what we have posted. These read and send nothing.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read)]
public sealed class OutboxReadTools(Outbox outbox)
{
    [McpServerTool(
        Name = "our_accounts", Title = "Our accounts",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The social accounts we post from: each one's name, platform, handle and URL, what we use it for, and the " +
        "platform's rules for a post (how long, how many images), and what the account can do: reply, quote, " +
        "repost, like, follow. Every tool that " +
        "acts takes an account by the name given here, and there is no default.")]
    public AccountsResult OurAccounts() => new(
        [.. outbox.Accounts.Select(a =>
        {
            var rules = outbox.Platform(a).Rules;
            return new AccountView(a.Name, a.Platform, "@" + a.Handle, a.Url, a.For, rules.MaxLength, rules.MaxImages, rules.Can, rules.Notes);
        })],
        "Pass an account's name as account to check_post and post. The same words for three accounts is three calls.");

    [McpServerTool(
        Name = "our_outbox", Title = "Our outbox",
        ReadOnly = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "What is waiting to go out, with about when, and what failed or lapsed in the last two days, with why. " +
        "Look here when you start work: a request can fail after the conversation that made it has ended, and " +
        "nobody else will see it. Give a request's id to read that one, whatever its state. Posts that went out " +
        "are in our_posts.")]
    public Task<OutboxResult> OurOutboxAsync(
        [Description("A request's id, to read just that one. Leave out for the whole outbox.")] Guid? request = null,
        CancellationToken cancellationToken = default) =>
        PostingTools.Call(async () =>
        {
            if (request is { } id)
            {
                var one = await outbox.GetAsync(id, cancellationToken) ?? throw new CheckProblem($"There is no request {id}.");
                var view = await outbox.ViewAsync(one, cancellationToken);
                return one.Open || one.State == PostRequest.Sent
                    ? new OutboxResult([view], [], PostingTools.Next(view))
                    : new OutboxResult([], [view], PostingTools.Next(view));
            }
            var (waiting, stopped) = await outbox.OutboxAsync(cancellationToken);
            return new OutboxResult(waiting, stopped, (waiting.Count, stopped.Count) switch
            {
                (0, 0) => "Nothing is waiting and nothing has failed.",
                (_, 0) => "These are waiting, not posted. withdraw takes one back.",
                _ => "Tell the person you're working with about each request under stopped: it did not go out, or " +
                     "may not have. failure says why and what to do. Ask again only if it is still wanted.",
            });
        });

    [McpServerTool(
        Name = "our_posts", Title = "Our posts",
        ReadOnly = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "What we have posted lately, newest first, read from the accounts themselves, so it includes posts made by " +
        "hand. Each has its URL, its text and link, and its counts where the platform gives them. A post made " +
        "through this service also has the request that made it and what it was about. Use it to see what we've " +
        "already said before saying it again.")]
    public Task<PostsResult> OurPostsAsync(
        [Description("One account's name, as our_accounts gives it. Leave out for every account.")] string? account = null,
        [Description("The most posts to read from each account, 1 to 50.")] int limit = 10,
        CancellationToken cancellationToken = default) =>
        PostingTools.Call(async () =>
        {
            var accounts = string.IsNullOrWhiteSpace(account) ? outbox.Accounts : [outbox.Account(account)];
            var posts = new List<OurPost>();
            var unread = new List<string>();
            foreach (var one in accounts)
            {
                try
                {
                    posts.AddRange(await outbox.Platform(one).RecentAsync(one, Math.Clamp(limit, 1, 50), cancellationToken));
                }
                catch (Exception e) when (e is PlatformBusy or PlatformRefused or SignInFailed or CheckProblem)
                {
                    unread.Add($"{one.Name} couldn't be read: {e.Message}");
                }
            }
            var made = (await outbox.ByUrlAsync([.. posts.Select(p => p.Url)], cancellationToken))
                .Where(r => r.Kind == PostRequest.Post)
                .GroupBy(r => r.Url!).ToDictionary(g => g.Key, g => g.First());
            return new PostsResult(
                [.. posts.OrderByDescending(p => p.PostedAt).Select(p => new PostView(
                    p.Account, p.Url, p.PostedAt, p.Text, p.Link, p.ReplyTo, p.Counts,
                    made.GetValueOrDefault(p.Url)?.Id, made.GetValueOrDefault(p.Url)?.About))],
                unread,
                unread.Count == 0
                    ? "These are out. Requests still waiting are in our_outbox."
                    : "Some accounts couldn't be read, so this is not everything we've posted: unread says which.");
        });
}

/// <summary>Checking a post sends nothing, so reading is enough to do it.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read + "," + McpRoles.PostsWrite)]
public sealed class CheckTools(Outbox outbox)
{
    [McpServerTool(
        Name = "check_post", Title = "Check a post",
        ReadOnly = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Says how a post would go out on one account, and sends nothing. It takes what post takes. It returns " +
        "the text as it will appear, its length against the platform's limit, the link as it will be sent and the " +
        "card the link shows, each mention and whether the account exists, the post it answers or quotes, and " +
        "about when it would go out. problems lists everything that would stop it; ok is true when nothing would. " +
        "Show the person you're working with what this returns before you call post with the same arguments.")]
    public Task<CheckResult> CheckPostAsync(
        [Description(PostingTools.AccountHelp)] string account,
        [Description(PostingTools.TextHelp)] string? text = null,
        [Description(PostingTools.LinkHelp)] string? link = null,
        [Description(PostingTools.ImagesHelp)] ImageRef[]? images = null,
        [Description(PostingTools.ReplyHelp)] string? reply_to = null,
        [Description(PostingTools.QuoteHelp)] string? quote = null,
        [Description(PostingTools.AboutHelp)] PostAbout? about = null,
        CancellationToken cancellationToken = default) =>
        PostingTools.Call(async () =>
        {
            var check = await outbox.CheckAsync(
                new PostDraft(account, text, PostingTools.Given(link), images, PostingTools.Given(reply_to), PostingTools.Given(quote)),
                about, cancellationToken);
            return new CheckResult(check, check switch
            {
                { Ok: false } => "This would be refused. Put right what problems lists, and check again.",
                { Outreach: true, Expected: not null } =>
                    "Nothing was sent. This is aimed at another account, so it would wait its turn and go out about " +
                    "expected. Show the person you're working with the text, the card and the wait, then call post " +
                    "with the same arguments.",
                _ => "Nothing was sent. Show the person you're working with the text and the card as given here, " +
                     "then call post with the same arguments. It would go out at once.",
            });
        });
}

/// <summary>The tools that act on our accounts. An agent asks; the service sends.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.PostsWrite)]
public sealed class PostingTools(Outbox outbox)
{
    internal const string AccountHelp = "The account to post as, by the name our_accounts gives it, like bluesky:projecteuthyna.com.";
    internal const string TextHelp =
        "The post's words, as a person would type them, with @mentions and #hashtags. Don't put the link here " +
        "if it should show as a card: give it as link. Needed unless the post is an image alone.";
    internal const string LinkHelp =
        "A URL the post links to, shown as a card. A link to our own site is tagged by the service so the site " +
        "can count the readers the post brought; don't add the tag yourself. Not together with images.";
    internal const string ImagesHelp =
        "Images made with make_image, each by its id and the version that was looked at. Their alt text goes with " +
        "them. Not together with link.";
    internal const string ReplyHelp =
        "The post this answers: its URL, or the id of a request of ours that hasn't gone out yet, which is how a " +
        "thread is asked for in order.";
    internal const string QuoteHelp = "The URL of a post to show beneath ours.";
    internal const string AboutHelp =
        "What the post is about, so our_posts can find it later: a story's slug, or a bill, vote or member. Left " +
        "out, it is taken from link when link is to a story or to a bill's page in the record.";

    [McpServerTool(
        Name = "post", Title = "Post",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Asks the service to post on one of our accounts: plain text, with a link, with images, as a reply or as a " +
        "quote. The service does the posting. A post of our own with nothing ahead of it goes out within a few " +
        "seconds and comes back sent, with its URL. A reply to, quote of or mention of another account waits its " +
        "turn, five minutes after the last, and comes back waiting with about when: waiting is not posted, so " +
        "don't say it is. Everything check_post checks is checked here, and a post with a problem is refused " +
        "with nothing sent. The same request twice is refused the second time. Call this only once the person " +
        "you're working with has seen what check_post returned for these arguments and said yes.")]
    public Task<RequestResult> PostAsync(
        [Description(AccountHelp)] string account,
        [Description(TextHelp)] string? text = null,
        [Description(LinkHelp)] string? link = null,
        [Description(ImagesHelp)] ImageRef[]? images = null,
        [Description(ReplyHelp)] string? reply_to = null,
        [Description(QuoteHelp)] string? quote = null,
        [Description(AboutHelp)] PostAbout? about = null,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            var request = await outbox.SubmitAsync(
                new PostDraft(account, text, Given(link), images, Given(reply_to), Given(quote)), about, cancellationToken);
            var view = await outbox.ViewAsync(await outbox.AnswerAsync(request, cancellationToken), cancellationToken);
            return new RequestResult(view, Next(view));
        });

    internal const string ActAccountHelp = "The account to act as, by the name our_accounts gives it, like bluesky:projecteuthyna.com.";

    [McpServerTool(
        Name = "repost", Title = "Repost",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Asks the service to repost a post on one of our accounts, which puts it in front of our followers under " +
        "our name, with no words of ours. To add words, use post with quote. It goes out within a few seconds " +
        "and comes back sent; subject is the post, with its author and how it starts. Reposting what we have " +
        "already reposted changes nothing. A repost is a public act in our name: call this only once the person " +
        "you're working with has seen the post and said yes. our_accounts says which accounts can repost.")]
    public Task<RequestResult> RepostAsync(
        [Description(ActAccountHelp)] string account,
        [Description("The URL of the post to repost.")] string post,
        CancellationToken cancellationToken = default) => ActAsync(PostRequest.Repost, account, post, cancellationToken);

    [McpServerTool(
        Name = "like", Title = "Like",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Asks the service to like a post from one of our accounts. Its author is told, and anyone can see that we " +
        "liked it. It goes out within a few seconds and comes back sent; subject is the post, with its author and " +
        "how it starts. Liking what we have already liked changes nothing. Call this only once the person " +
        "you're working with has agreed to it. our_accounts says which accounts can like.")]
    public Task<RequestResult> LikeAsync(
        [Description(ActAccountHelp)] string account,
        [Description("The URL of the post to like.")] string post,
        CancellationToken cancellationToken = default) => ActAsync(PostRequest.Like, account, post, cancellationToken);

    [McpServerTool(
        Name = "follow", Title = "Follow",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description(
        "Asks the service to follow an account from one of ours. The account is told, and who we follow is public. " +
        "A follow reaches out to another account, so it waits its turn with replies and mentions, five minutes " +
        "after the last, and can come back waiting with about when: waiting is not followed. subject is the " +
        "account, with its name and how it describes itself. Following an account we already follow changes " +
        "nothing. Call this only once the person you're working with has agreed to it. our_accounts says which " +
        "accounts can follow.")]
    public Task<RequestResult> FollowAsync(
        [Description(ActAccountHelp)] string account,
        [Description("The account to follow: its handle, like @example.bsky.social, or its profile's URL.")] string who,
        CancellationToken cancellationToken = default) => ActAsync(PostRequest.Follow, account, who, cancellationToken);

    private Task<RequestResult> ActAsync(string kind, string account, string subject, CancellationToken cancellationToken) =>
        Call(async () =>
        {
            var request = await outbox.SubmitActAsync(kind, account, subject, cancellationToken);
            var view = await outbox.ViewAsync(await outbox.AnswerAsync(request, cancellationToken), cancellationToken);
            return new RequestResult(view, Next(view));
        });

    [McpServerTool(
        Name = "withdraw", Title = "Withdraw a request",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Takes back a request that is still waiting, so it is never sent. There is no editing a request: withdraw " +
        "it and ask again. A request that has been sent can't be withdrawn, and no tool takes a post down or " +
        "undoes a repost, like or follow.")]
    public Task<RequestResult> WithdrawAsync(
        [Description("The request's id, as post and our_outbox give it.")] Guid request,
        CancellationToken cancellationToken = default) =>
        Call(async () =>
        {
            var view = await outbox.ViewAsync(await outbox.WithdrawAsync(request, cancellationToken), cancellationToken);
            return new RequestResult(view, "Withdrawn: it will not be sent. A request that answered this one will fail, since there is nothing to answer.");
        });

    internal static string Next(RequestView request) => request.State switch
    {
        PostRequest.Sent when request.Kind != PostRequest.Post => $"Done: the {request.Kind} is made. subject is what it was of.",
        PostRequest.Sent => "It is posted, at url.",
        PostRequest.Lapsed or PostRequest.Failed when request.Kind != PostRequest.Post =>
            $"The {request.Kind} was not made, or may not have been: failure says which. Tell the person you're working with.",
        PostRequest.Waiting when request.Expected is { } at =>
            $"It is waiting, not {(request.Kind == PostRequest.Post ? "posted" : "done")}. It should go out about {at:HH:mm} UTC" +
            (request.Behind > 0 ? $", behind {request.Behind} other{(request.Behind == 1 ? "" : "s")}" : "") +
            ". our_outbox with this id says what became of it; withdraw takes it back.",
        PostRequest.Waiting or PostRequest.Sending =>
            "It is being sent, and isn't out yet. Call our_outbox with this id in a few seconds to see whether it went out.",
        PostRequest.Withdrawn => "It was withdrawn and will not be sent.",
        PostRequest.Lapsed => "It waited too long and was not sent. Ask again with post if it is still wanted.",
        _ => "It was not posted, or may not have been: failure says which, and what to do. Tell the person you're working with.",
    };

    internal static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
        catch (ShareImagesAccessException)
        {
            throw new McpException(
                "The site's API didn't accept the social service's identity, so the images couldn't be read. That " +
                "is a fault in how the service is set up, and trying again won't help.");
        }
        catch (Exception e) when (e is DbException or Azure.Identity.AuthenticationFailedException or TimeoutException)
        {
            throw new McpException(
                "The outbox's database didn't answer, so nothing was asked for or changed. Try again in a minute.");
        }
        catch (Exception e) when (e is HttpRequestException or ExecutionRejectedException)
        {
            throw new McpException("The site's API didn't answer, so nothing was sent. Try again in a minute.");
        }
    }
}

public sealed record AccountView(
    string Name, string Platform, string Handle, string Url, string For, int MaxLength, int MaxImages,
    IReadOnlyList<string> Can, IReadOnlyList<string> Notes);

public sealed record AccountsResult(IReadOnlyList<AccountView> Accounts, string Next);

public sealed record CheckResult(CheckedPost Check, string Next);

public sealed record RequestResult(RequestView Request, string Next);

public sealed record OutboxResult(IReadOnlyList<RequestView> Waiting, IReadOnlyList<RequestView> Stopped, string Next);

public sealed record PostView(
    string Account, string Url, DateTimeOffset? PostedAt, string Text, string? Link, string? ReplyTo, PostCounts? Counts,
    Guid? Request, PostAbout? About);

public sealed record PostsResult(IReadOnlyList<PostView> Posts, IReadOnlyList<string> Unread, string Next);
