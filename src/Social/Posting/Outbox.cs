using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Social.Images;
using Social.Posting.Platforms;
using Social.Commissioning;

namespace Social.Posting;

/// <summary>A post as it would go out, and anything that stops it. What check_post returns.</summary>
public sealed record CheckedPost(
    bool Ok, string Account, string Platform, string Text, int Length, int Limit, string? Link, LinkCard? Card,
    IReadOnlyList<MentionSeen> Mentions, IReadOnlyList<string> Tags, string? Topic, TargetView? ReplyTo,
    TargetView? Quote, IReadOnlyList<ImageView> Images, PostAbout? About, bool Outreach, DateTimeOffset? Expected,
    int Behind, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

public sealed record TargetView(string? Url, Guid? Request, string Author, string Text);

public sealed record ImageView(Guid Image, string Version, string Url, string Alt);

/// <summary>A request as an agent sees it.</summary>
public sealed record RequestView(
    Guid Id, string Kind, string State, string Account, TargetView? Subject, string Text, string? Link, string? ReplyTo, string? Quote, PostAbout? About,
    bool Outreach, DateTimeOffset CreatedAt, DateTimeOffset? Expected, int? Behind, DateTimeOffset? LapsesAt,
    string? Url, DateTimeOffset? SentAt, string? Failure);

/// <summary>
/// The outbox: an agent asks for a post, and the service sends it when its
/// turn comes. Our own posts go at once; what is aimed at other accounts is
/// spaced out, account by account.
/// </summary>
public sealed class Outbox(
    IOutboxStore store, IEnumerable<IPlatform> platforms, IShareImagesApi images, ILinkCards cards,
    IOptions<PostingOptions> options, IOptions<RecordOptions> record, TimeProvider time, ILogger<Outbox> logger)
{
    private static readonly string[] OpenStates = [PostRequest.Waiting, PostRequest.Sending];
    private readonly SemaphoreSlim work = new(0, int.MaxValue);
    private readonly PostingOptions settings = options.Value;
    private readonly Lock ordering = new();
    private DateTimeOffset lastMade;

    public IReadOnlyList<Account> Accounts => settings.AllAccounts();

    public IPlatform Platform(Account account) =>
        platforms.FirstOrDefault(p => p.Name == account.Platform)
        ?? throw new CheckProblem($"The service doesn't know how to post to {account.Platform}.");

    public Account Account(string? name)
    {
        var accounts = Accounts;
        return accounts.FirstOrDefault(a => string.Equals(a.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new CheckProblem(
                $"\"{name}\" is not one of our accounts. They are: {string.Join(", ", accounts.Select(a => a.Name))}. " +
                "our_accounts says what each is for.");
    }

    private sealed record Checked(CheckedPost View, Account Account, Prepared Prepared, PostRequest? Parent);

    /// <summary>Everything that can be known about a post before it is sent. Sends nothing.</summary>
    public async Task<CheckedPost> CheckAsync(PostDraft draft, PostAbout? about, CancellationToken cancellationToken) =>
        (await CheckedAsync(draft, about, cancellationToken)).View;

    private async Task<Checked> CheckedAsync(PostDraft draft, PostAbout? about, CancellationToken cancellationToken)
    {
        var account = Account(draft.Account);
        var platform = Platform(account);
        var rules = platform.Rules;
        var problems = new List<string>();
        var text = (draft.Text ?? "").Trim();
        var given = draft.Images ?? [];

        if (text.Length == 0 && given.Count == 0)
        {
            problems.Add("A post needs text, or an image.");
        }
        var link = string.IsNullOrWhiteSpace(draft.Link) ? null : draft.Link.Trim();
        if (link is not null && PostText.LinkProblem(link) is { } wrong)
        {
            problems.Add(wrong);
            link = null;
        }
        if (link is not null && given.Count > 0)
        {
            problems.Add(
                "A post takes a link or images, not both. To have both, leave link out and write the URL in the text.");
        }
        if (given.Count > rules.MaxImages)
        {
            problems.Add($"{account.Platform} takes {rules.MaxImages} image{(rules.MaxImages == 1 ? "" : "s")} in a post, and this has {given.Count}.");
        }

        var prepared = new List<PreparedImage>();
        foreach (var image in given)
        {
            try
            {
                var made = await images.GetAsync(image.Image, cancellationToken);
                if (made.Status != ShareImage.Ready || made.Stored is null)
                {
                    problems.Add($"Image {image.Image} is {made.Status}, not ready. Call get_image until it is, and show its preview first.");
                }
                else if (made.Version != image.Version)
                {
                    problems.Add(
                        $"Image {image.Image} has been revised since version {image.Version}; it is now {made.Version}. " +
                        "Show that version's preview before posting it.");
                }
                else
                {
                    prepared.Add(new PreparedImage(
                        made.Image, made.Version, made.Stored.Url, made.Stored.Sha256, made.Alt,
                        made.Stored.Width, made.Stored.Height, made.Stored.Bytes));
                }
            }
            catch (ShareImageProblem problem)
            {
                problems.Add($"Image {image.Image}: {Refusals.Say(problem)}");
            }
        }

        var (replyTo, parent) = await TargetAsync(
            draft.ReplyTo, "reply_to", PlatformRules.Reply, account, platform, problems, cancellationToken);
        var (quote, _) = await TargetAsync(
            draft.Quote, "quote", PlatformRules.Quote, account, platform, problems, cancellationToken, requestAllowed: false);

        LinkCard? card = null;
        string? cardProblem = null;
        if (link is not null)
        {
            try
            {
                card = await cards.ReadAsync(link, cancellationToken);
            }
            catch (CheckProblem e)
            {
                cardProblem = e.Message;
            }
        }

        var checkedText = await platform.CheckAsync(
            new CheckInput(account, text, link, prepared, replyTo, quote, card, cardProblem), cancellationToken);
        problems.AddRange(checkedText.Problems);

        about ??= AboutFrom(link);
        var ready = new Prepared(
            checkedText.Text, checkedText.Link, prepared, parent is { Open: true } ? null : replyTo, quote,
            checkedText.Topic, checkedText.MentionIds);

        // When it would go out, were it asked for now.
        var (expected, behind) = (null as DateTimeOffset?, 0);
        if (checkedText.Outreach)
        {
            var now = time.GetUtcNow();
            var open = await store.ListAsync(OpenStates, null, cancellationToken);
            var slots = Plan(now, open, await LastOutreachAsync(now, cancellationToken));
            var ahead = slots.Where(s => s.Request.Outreach && s.Request.Account == account.Name).ToList();
            var free = ahead.Count > 0
                ? ahead.Max(s => s.At) + settings.OutreachGap
                : (await LastOutreachAsync(now, cancellationToken)).GetValueOrDefault(account.Name) + settings.OutreachGap;
            (expected, behind) = (free > now ? free : null, ahead.Count);
        }

        var view = new CheckedPost(
            problems.Count == 0, account.Name, account.Platform, checkedText.Text, checkedText.Length, rules.MaxLength,
            checkedText.Link, card, checkedText.Mentions, checkedText.Tags, checkedText.Topic,
            replyTo is null ? null : new TargetView(parent is null ? replyTo.Url : parent.Url, parent?.Id, replyTo.Author, replyTo.Text),
            quote is null ? null : new TargetView(quote.Url, null, quote.Author, quote.Text),
            [.. prepared.Select(i => new ImageView(i.Image, i.Version, i.Url, i.Alt))],
            about, checkedText.Outreach, expected, behind, problems, checkedText.Warnings);
        return new Checked(view, account, ready, parent);
    }

    /// <summary>The post being answered or quoted: one on the platform, by its URL, or one of our own requests, by its id.</summary>
    private async Task<(TargetPost? Target, PostRequest? Parent)> TargetAsync(
        string? given, string argument, string ability, Account account, IPlatform platform, List<string> problems,
        CancellationToken cancellationToken, bool requestAllowed = true)
    {
        if (string.IsNullOrWhiteSpace(given))
        {
            return (null, null);
        }
        if (!platform.Rules.Can.Contains(ability))
        {
            problems.Add($"{argument}: a {ability} isn't something the service can do on {account.Platform} yet.");
            return (null, null);
        }
        if (Guid.TryParse(given.Trim(), out var id))
        {
            var parent = requestAllowed ? await store.GetAsync(id, cancellationToken) : null;
            if (parent is null)
            {
                problems.Add(requestAllowed
                    ? $"{argument}: there is no request {id}."
                    : $"{argument} takes a post's URL, not a request id.");
                return (null, null);
            }
            if (parent.Kind != PostRequest.Post)
            {
                problems.Add($"{argument}: request {id} is a {parent.Kind}, not a post, so there is nothing to answer.");
                return (null, null);
            }
            if (parent.Account != account.Name)
            {
                problems.Add($"{argument}: request {id} is for {parent.Account}, and this post is for {account.Name}.");
                return (null, null);
            }
            if (parent.State is not (PostRequest.Waiting or PostRequest.Sending or PostRequest.Sent))
            {
                problems.Add($"{argument}: request {id} is {parent.State}, so there is nothing to answer.");
                return (null, null);
            }
            var own = new TargetPost(
                parent.Url ?? "", "@" + account.Handle, PostText.Excerpt(parent.Prepared.Text), true,
                parent.SentRef?.DeepClone().AsObject() ?? []);
            return (own, parent);
        }
        try
        {
            return (await platform.FindPostAsync(account, given, cancellationToken), null);
        }
        catch (CheckProblem e)
        {
            problems.Add($"{argument}: {e.Message}");
            return (null, null);
        }
    }

    /// <summary>What a link to our own site is about: a story, or a bill's page in the record.</summary>
    private PostAbout? AboutFrom(string? link)
    {
        if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || !uri.Host.EndsWith(record.Value.SiteBaseUrl.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        return parts switch
        {
            ["stories", var slug] => new PostAbout(Story: slug),
            ["the-record", "legislation", var bill] => new PostAbout(Bill: bill),
            _ => null,
        };
    }

    /// <summary>
    /// Takes a request. It is refused, with every problem named, unless it
    /// passes the same checks as check_post; and refused as a repeat when
    /// the same request is already waiting or has just been sent.
    /// </summary>
    public async Task<PostRequest> SubmitAsync(PostDraft draft, PostAbout? about, CancellationToken cancellationToken)
    {
        var check = await CheckedAsync(draft, about, cancellationToken);
        if (!check.View.Ok)
        {
            throw new CheckProblem("Nothing was sent. " + string.Join(' ', check.View.Problems));
        }
        var now = time.GetUtcNow();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            account = check.Account.Name, check.Prepared.Text, check.Prepared.Link,
            images = check.Prepared.Images.Select(i => $"{i.Image}@{i.Version}"),
            replyTo = draft.ReplyTo?.Trim(), quote = draft.Quote?.Trim(),
        }))));
        if (await store.RepeatAsync(fingerprint, now - settings.RepeatWindow, cancellationToken) is { } first)
        {
            throw new CheckProblem(first.State == PostRequest.Sent
                ? $"Nothing was sent: this is the same as request {first.Id}, which went out a moment ago at {first.Url}."
                : $"Nothing was sent: this is the same as request {first.Id}, which is {first.State}. our_outbox shows it.");
        }

        var lifetime = check.View.Outreach ? settings.OutreachLifetime : settings.OwnPostLifetime;
        var lapses = now + lifetime;
        if (check.Parent is { Open: true } parent && parent.LapsesAt + settings.OwnPostLifetime > lapses)
        {
            lapses = parent.LapsesAt + settings.OwnPostLifetime;
        }
        var request = new PostRequest
        {
            Id = Guid.NewGuid(), Account = check.Account.Name, Outreach = check.View.Outreach, State = PostRequest.Waiting,
            Fingerprint = fingerprint, Draft = draft, Prepared = check.Prepared, About = check.View.About,
            DependsOn = check.Parent is { Open: true } ? check.Parent.Id : null, CreatedAt = Made(now), LapsesAt = lapses,
        };
        await store.AddAsync(request, cancellationToken);
        Nudge();
        return request;
    }

    /// <summary>
    /// Takes a request to repost or like a post, or to follow an account. A
    /// follow reaches out to another account, so it waits its turn with the
    /// replies; a repost or a like goes at once.
    /// </summary>
    public async Task<PostRequest> SubmitActAsync(string kind, string accountName, string subject, CancellationToken cancellationToken)
    {
        var account = Account(accountName);
        var platform = Platform(account);
        if (!platform.Rules.Can.Contains(kind))
        {
            throw new CheckProblem(
                $"Nothing was done: a {kind} isn't something the service can do on {account.Platform} yet. " +
                "our_accounts says what each account can do.");
        }
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new CheckProblem(kind == PostRequest.Follow ? "Say which account to follow." : $"Say which post to {kind}, by its URL.");
        }
        TargetPost target;
        try
        {
            target = kind == PostRequest.Follow
                ? await platform.FindAccountAsync(account, subject, cancellationToken)
                : await platform.FindPostAsync(account, subject, cancellationToken);
        }
        catch (CheckProblem e)
        {
            throw new CheckProblem("Nothing was done. " + e.Message);
        }
        if (kind == PostRequest.Follow && target.Ours)
        {
            throw new CheckProblem($"Nothing was done: {target.Author} is the account itself.");
        }

        var now = time.GetUtcNow();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            kind, account = account.Name, subject = target.Ref.Text("uri") ?? target.Ref.Text("did") ?? target.Url,
        }))));
        if (await store.RepeatAsync(fingerprint, now - settings.RepeatWindow, cancellationToken) is { } first)
        {
            throw new CheckProblem(first.State == PostRequest.Sent
                ? $"Nothing was done: this is the same as request {first.Id}, which was done a moment ago."
                : $"Nothing was done: this is the same as request {first.Id}, which is {first.State}. our_outbox shows it.");
        }
        var request = new PostRequest
        {
            Id = Guid.NewGuid(), Kind = kind, Account = account.Name, Outreach = kind == PostRequest.Follow,
            State = PostRequest.Waiting, Fingerprint = fingerprint,
            Draft = new PostDraft(account.Name, null, null, null, null, null),
            Prepared = new Prepared("", null, [], null, null, null, new Dictionary<string, string>(), target),
            CreatedAt = Made(now), LapsesAt = now + settings.ActLifetime,
        };
        await store.AddAsync(request, cancellationToken);
        Nudge();
        return request;
    }

    /// <summary>Requests go out in the order they were asked for, so no two are made at the same instant.</summary>
    private DateTimeOffset Made(DateTimeOffset now)
    {
        lock (ordering)
        {
            return lastMade = now > lastMade ? now : lastMade.AddTicks(10);
        }
    }

    /// <summary>
    /// Waits a few seconds for a request that can go at once, so the agent
    /// gets the URL in the same answer. A request that has to wait its turn
    /// comes back as waiting straight away.
    /// </summary>
    public async Task<PostRequest> AnswerAsync(PostRequest request, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        while (time.GetElapsedTime(started) < settings.AnswerWait)
        {
            var current = await store.GetAsync(request.Id, cancellationToken) ?? request;
            if (!current.Open)
            {
                return current;
            }
            if (current.State == PostRequest.Waiting)
            {
                var now = time.GetUtcNow();
                var slot = (await SlotsAsync(now, cancellationToken)).FirstOrDefault(s => s.Request.Id == request.Id);
                if (slot is null)
                {
                    // It was sent, or withdrawn, between the two reads: what was read is out of date.
                    continue;
                }
                if (slot.Blocked || slot.At > now + settings.AnswerWait)
                {
                    // The slots come from two reads. A request sent between them is planned
                    // behind itself, so it is waiting only if it still is after both.
                    var after = await store.GetAsync(request.Id, cancellationToken) ?? request;
                    if (after.State != PostRequest.Waiting)
                    {
                        continue;
                    }
                    return after;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
        return await store.GetAsync(request.Id, cancellationToken) ?? request;
    }

    public async Task<PostRequest> WithdrawAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await store.GetAsync(id, cancellationToken) ?? throw new CheckProblem($"There is no request {id}.");
        if (request.State == PostRequest.Waiting)
        {
            var withdrawn = request with { State = PostRequest.Withdrawn, DoneAt = time.GetUtcNow() };
            if (await store.UpdateAsync(withdrawn, PostRequest.Waiting, cancellationToken))
            {
                return withdrawn;
            }
            request = await store.GetAsync(id, cancellationToken) ?? request;
        }
        throw new CheckProblem(request.State switch
        {
            PostRequest.Sent when request.Kind != PostRequest.Post => $"Request {id} has already been done, and no tool undoes a {request.Kind}.",
            PostRequest.Sent => $"Request {id} has already been sent: {request.Url}. No tool takes a post down.",
            PostRequest.Sending => $"Request {id} is being sent right now, and can't be withdrawn.",
            _ => $"Request {id} is {request.State}; there is nothing to withdraw.",
        });
    }

    public Task<PostRequest?> GetAsync(Guid id, CancellationToken cancellationToken) => store.GetAsync(id, cancellationToken);

    /// <summary>What is waiting to go out, and what failed or lapsed lately.</summary>
    public async Task<(IReadOnlyList<RequestView> Waiting, IReadOnlyList<RequestView> Stopped)> OutboxAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var slots = await SlotsAsync(now, cancellationToken);
        var stopped = await store.ListAsync([PostRequest.Failed, PostRequest.Lapsed], now - settings.OutboxMemory, cancellationToken);
        return ([.. slots.Select(s => View(s.Request, s))], [.. stopped.OrderByDescending(r => r.DoneAt).Select(r => View(r, null))]);
    }

    public async Task<RequestView> ViewAsync(PostRequest request, CancellationToken cancellationToken)
    {
        var slot = request.Open
            ? (await SlotsAsync(time.GetUtcNow(), cancellationToken)).FirstOrDefault(s => s.Request.Id == request.Id)
            : null;
        return View(request, slot);
    }

    /// <summary>The requests that made the posts at these URLs, for what each was about.</summary>
    public Task<IReadOnlyList<PostRequest>> ByUrlAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken) =>
        urls.Count == 0 ? Task.FromResult<IReadOnlyList<PostRequest>>([]) : store.ByUrlAsync(urls, cancellationToken);

    private static RequestView View(PostRequest request, Slot? slot) => new(
        request.Id, request.Kind, request.State, request.Account,
        request.Prepared.Subject is { } subject ? new TargetView(subject.Url, null, subject.Author, subject.Text) : null,
        request.Prepared.Text, request.Prepared.Link,
        request.Draft.ReplyTo, request.Draft.Quote, request.About, request.Outreach, request.CreatedAt,
        request.State == PostRequest.Waiting ? slot?.At : null,
        request.State == PostRequest.Waiting ? slot?.Behind : null,
        request.Open ? request.LapsesAt : null,
        request.Url, request.State == PostRequest.Sent ? request.DoneAt : null, request.Failure);

    // The sender's side.

    public void Nudge() => work.Release();

    /// <summary>Until a request arrives, or the tick passes.</summary>
    public async Task WaitForWorkAsync(CancellationToken cancellationToken)
    {
        await work.WaitAsync(settings.Tick, cancellationToken);
        while (work.CurrentCount > 0 && await work.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
        }
    }

    /// <summary>A request in the order of sending. <see cref="Blocked"/>: it answers a request of ours that hasn't gone out.</summary>
    public sealed record Slot(PostRequest Request, DateTimeOffset At, int Behind, bool Blocked);

    private async Task<IReadOnlyList<Slot>> SlotsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        Plan(now, await store.ListAsync(OpenStates, null, cancellationToken), await LastOutreachAsync(now, cancellationToken));

    /// <summary>When each account last reached out: what the spacing is counted from.</summary>
    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> LastOutreachAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var recent = await store.ListAsync([PostRequest.Sent, PostRequest.Failed], now - settings.OutreachGap - settings.Stuck, cancellationToken);
        return recent
            .Where(r => r.Outreach && (r.State == PostRequest.Sent || r.MayHaveGoneOut))
            .GroupBy(r => r.Account)
            .ToDictionary(g => g.Key, g => g.Max(r => r.State == PostRequest.Sent ? r.DoneAt ?? r.CreatedAt : r.SendingAt ?? r.CreatedAt));
    }

    /// <summary>
    /// When each open request can go. Our own posts go now. Acts aimed at
    /// other accounts go one at a time for each account of ours, a gap apart,
    /// oldest first.
    /// </summary>
    public IReadOnlyList<Slot> Plan(
        DateTimeOffset now, IReadOnlyList<PostRequest> open, IReadOnlyDictionary<string, DateTimeOffset> lastOutreach)
    {
        var free = lastOutreach.ToDictionary(l => l.Key, l => l.Value + settings.OutreachGap);
        var ahead = new Dictionary<string, int>();
        var slots = new Dictionary<Guid, Slot>();
        foreach (var request in open.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id))
        {
            if (request.State == PostRequest.Sending)
            {
                if (request.Outreach)
                {
                    free[request.Account] = now + settings.OutreachGap;
                    ahead[request.Account] = ahead.GetValueOrDefault(request.Account) + 1;
                }
                slots[request.Id] = new Slot(request, now, 0, false);
                continue;
            }
            var at = request.NotBefore is { } later && later > now ? later : now;
            var blocked = false;
            if (request.DependsOn is { } parent)
            {
                if (slots.TryGetValue(parent, out var first))
                {
                    blocked = true;
                    at = first.At > at ? first.At : at;
                }
            }
            var behind = 0;
            if (request.Outreach)
            {
                if (free.TryGetValue(request.Account, out var gap) && gap > at)
                {
                    at = gap;
                }
                behind = ahead.GetValueOrDefault(request.Account);
                free[request.Account] = at + settings.OutreachGap;
                ahead[request.Account] = behind + 1;
            }
            slots[request.Id] = new Slot(request, at, behind, blocked);
        }
        return [.. slots.Values.OrderBy(s => s.Request.CreatedAt).ThenBy(s => s.Request.Id)];
    }

    /// <summary>
    /// One turn of the sender: tidy what has lapsed or was cut off, then send
    /// the first request that is due. True when something was sent or tried,
    /// so the caller looks again straight away.
    /// </summary>
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var turn = await store.TakeTurnAsync(cancellationToken);
        if (turn is null)
        {
            return false;
        }
        var now = time.GetUtcNow();
        var open = await store.ListAsync(OpenStates, null, cancellationToken);

        foreach (var cut in open.Where(r => r.State == PostRequest.Sending && r.SendingAt + settings.Stuck < now))
        {
            await store.UpdateAsync(cut with
            {
                State = PostRequest.Failed, DoneAt = now, MayHaveGoneOut = true,
                Failure = "The service stopped while this was being sent, so it may or may not have gone out. " +
                          "Look at our_posts before asking for it again.",
            }, PostRequest.Sending, cancellationToken);
        }
        foreach (var late in open.Where(r => r.State == PostRequest.Waiting && r.LapsesAt <= now))
        {
            await store.UpdateAsync(late.Outreach
                ? late with
                {
                    State = PostRequest.Lapsed, DoneAt = now,
                    Failure = "It waited too long to still be worth sending. Ask again if it still is." +
                              (late.Failure is null ? "" : $" The last attempt: {late.Failure}"),
                }
                : late with
                {
                    State = PostRequest.Failed, DoneAt = now,
                    Failure = $"It couldn't be sent for {Words(late.Kind == PostRequest.Post ? settings.OwnPostLifetime : settings.ActLifetime)}. The last attempt: {late.Failure ?? "none was made"}",
                }, PostRequest.Waiting, cancellationToken);
        }

        open = await store.ListAsync(OpenStates, null, cancellationToken);
        foreach (var slot in Plan(now, open, await LastOutreachAsync(now, cancellationToken)))
        {
            var request = slot.Request;
            if (request.State != PostRequest.Waiting)
            {
                continue;
            }
            PostRequest? parent = null;
            if (request.DependsOn is { } first)
            {
                parent = await store.GetAsync(first, cancellationToken);
                if (parent is null || parent.State is not (PostRequest.Waiting or PostRequest.Sending or PostRequest.Sent))
                {
                    await store.UpdateAsync(request with
                    {
                        State = PostRequest.Failed, DoneAt = now,
                        Failure = $"The post it answers, request {first}, was {parent?.State ?? "not found"}, so there was nothing to answer.",
                    }, PostRequest.Waiting, cancellationToken);
                    return true;
                }
                if (parent.State != PostRequest.Sent)
                {
                    continue;
                }
            }
            if (slot.At > now)
            {
                continue;
            }
            await SendAsync(request, parent, now, cancellationToken);
            return true;
        }
        return false;
    }

    private async Task SendAsync(PostRequest request, PostRequest? parent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var sending = request with { State = PostRequest.Sending, SendingAt = now, Attempts = request.Attempts + 1 };
        if (!await store.UpdateAsync(sending, PostRequest.Waiting, cancellationToken))
        {
            return; // Withdrawn in the meantime.
        }
        PostRequest done;
        try
        {
            var account = Account(request.Account);
            var post = parent is null
                ? request.Prepared
                : request.Prepared with
                {
                    ReplyTo = new TargetPost(parent.Url ?? "", "@" + account.Handle, "", true, parent.SentRef?.DeepClone().AsObject() ?? []),
                };
            var sent = request.Kind == PostRequest.Post
                ? await Platform(account).SendAsync(account, post, cancellationToken)
                : await Platform(account).ActAsync(
                    account, request.Kind,
                    request.Prepared.Subject ?? throw new PlatformRefused($"The service lost track of what to {request.Kind}. Ask again."),
                    cancellationToken);
            done = sending with { State = PostRequest.Sent, DoneAt = time.GetUtcNow(), Url = sent.Url, SentRef = sent.Ref, Failure = null };
        }
        catch (PlatformBusy e)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, sending.Attempts - 1)));
            done = sending with { State = PostRequest.Waiting, SendingAt = null, NotBefore = now + wait, Failure = e.Message };
        }
        catch (Exception e) when (e is PlatformRefused or SignInFailed or CheckProblem)
        {
            done = sending with { State = PostRequest.Failed, DoneAt = time.GetUtcNow(), Failure = e.Message };
        }
        catch (OutcomeUnknown e)
        {
            done = sending with
            {
                State = PostRequest.Failed, DoneAt = time.GetUtcNow(), MayHaveGoneOut = true,
                Failure = $"{e.Message} Look at our_posts before asking for it again.",
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // What went wrong is logged by kind only: a post's words don't belong in a log.
            logger.LogError("Sending request {Request} failed with {Fault}", request.Id, e.GetType().Name);
            done = sending with
            {
                State = PostRequest.Failed, DoneAt = time.GetUtcNow(), MayHaveGoneOut = true,
                Failure = "The service hit a fault while sending this, so it may or may not have gone out. " +
                          "Look at our_posts before asking for it again.",
            };
        }
        await store.UpdateAsync(done, PostRequest.Sending, cancellationToken);
        logger.LogInformation("Request {Request} for {Account} is {State}", request.Id, request.Account, done.State);
    }

    private static string Words(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#} hour{(span.TotalHours == 1 ? "" : "s")}" : $"{span.TotalMinutes:0} minutes";
}

/// <summary>Sends what is in the outbox, for as long as the service runs.</summary>
public sealed class Sender(Outbox outbox, IOutboxStore store, ILogger<Sender> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var prepared = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!prepared)
                {
                    await store.PrepareAsync(stoppingToken);
                    prepared = true;
                }
                while (await outbox.RunOnceAsync(stoppingToken))
                {
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError("The sender's turn failed with {Fault}", e.GetType().Name);
            }
            try
            {
                await outbox.WaitForWorkAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
