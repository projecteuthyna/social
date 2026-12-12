using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Social.Commissioning;
using Social.Posting;
using Social.Posting.Platforms;
using Xunit;

namespace Social.Tests;

/// <summary>A platform that does what a test tells it, so the outbox's own rules can be seen.</summary>
public sealed class FakePlatform : IPlatform
{
    public string Name => "bluesky";
    public PlatformRules Rules { get; } = new(
        300, 4,
        [PlatformRules.Link, PlatformRules.Images, PlatformRules.Reply, PlatformRules.Quote, PlatformRules.Like, PlatformRules.Follow],
        []);
    public List<Prepared> Sent { get; } = [];
    public List<(string Kind, string Of)> Acts { get; } = [];
    public Exception? FailActs { get; set; }

    public Task<TargetPost> FindAccountAsync(Account account, string who, CancellationToken cancellationToken) =>
        Task.FromResult(new TargetPost($"https://bsky.app/profile/{who}", "@" + who, "A made-up account", false, new JsonObject { ["did"] = "did:plc:" + who }));

    public Task<SentPost> ActAsync(Account account, string kind, TargetPost subject, CancellationToken cancellationToken)
    {
        if (FailActs is not null)
        {
            throw FailActs;
        }
        Acts.Add((kind, subject.Url));
        return Task.FromResult(new SentPost(subject.Url, new JsonObject { ["uri"] = "at://made-up/" + Acts.Count }));
    }
    public Func<Prepared, Exception?>? Fail { get; set; }

    public Task<TargetPost> FindPostAsync(Account account, string url, CancellationToken cancellationToken) =>
        url.Contains("/gone", StringComparison.Ordinal)
            ? throw new CheckProblem($"There is no post at {url}.")
            : Task.FromResult(new TargetPost(url, "@rep.example.com", "A made-up post.", url.Contains("projecteuthyna.com", StringComparison.Ordinal), new JsonObject { ["uri"] = url }));

    public Task<PlatformCheck> CheckAsync(CheckInput input, CancellationToken cancellationToken)
    {
        var problems = input.Text.Length > Rules.MaxLength ? new[] { "The text is too long." } : [];
        var outreach = input.ReplyTo is { Ours: false } || input.Quote is { Ours: false } || input.Text.Contains("@rep", StringComparison.Ordinal);
        return Task.FromResult(new PlatformCheck(
            input.Text, input.Text.Length, input.Link, [], [], null, outreach, problems, [], new Dictionary<string, string>()));
    }

    public Task<SentPost> SendAsync(Account account, Prepared post, CancellationToken cancellationToken)
    {
        if (Fail?.Invoke(post) is { } failure)
        {
            throw failure;
        }
        Sent.Add(post);
        var url = $"https://bsky.app/profile/projecteuthyna.com/post/3sent{Sent.Count}";
        return Task.FromResult(new SentPost(url, new JsonObject { ["uri"] = url }));
    }

    public Task<IReadOnlyList<OurPost>> RecentAsync(Account account, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<OurPost>>([]);
}

public sealed class NoCards : ILinkCards
{
    public Task<LinkCard> ReadAsync(string url, CancellationToken cancellationToken) =>
        Task.FromResult(new LinkCard(url, "A made-up story", "", null));

    public Task<(byte[] Bytes, string ContentType)> FetchAsync(string url, CancellationToken cancellationToken) =>
        Task.FromResult((new byte[16], "image/png"));
}

/// <summary>The outbox's rules: what goes at once, what waits, what lapses and what is never sent twice.</summary>
public sealed class OutboxTests
{
    private const string Us = "bluesky:projecteuthyna.com";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock clock = new(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOutboxStore store = new();
    private readonly FakePlatform platform = new();
    private readonly FakeShareImagesApi images = new();
    private readonly Outbox outbox;

    public OutboxTests()
    {
        var options = new PostingOptions { AnswerWait = TimeSpan.Zero };
        options.Accounts["bluesky"] = new AccountOptions { Platform = "bluesky", Handle = "projecteuthyna.com", Id = "did:plc:us" };
        outbox = new Outbox(
            store, [platform], images, new NoCards(), Options.Create(options), Options.Create(new RecordOptions()),
            clock, NullLogger<Outbox>.Instance);
    }

    private static PostDraft Draft(string text, string? replyTo = null, string? link = null, string? quote = null) =>
        new(Us, text, link, null, replyTo, quote);

    private Task<PostRequest> Ask(string text, string? replyTo = null, string? link = null) =>
        outbox.SubmitAsync(Draft(text, replyTo, link), null, Ct);

    private async Task<int> Run()
    {
        var turns = 0;
        while (await outbox.RunOnceAsync(Ct))
        {
            turns++;
        }
        return turns;
    }

    private async Task<PostRequest> Now(PostRequest request) => (await store.GetAsync(request.Id, Ct))!;

    /// <summary>A store where something can happen just before the open requests are read.</summary>
    private sealed class InterruptedStore(IOutboxStore inner) : IOutboxStore
    {
        public Func<Task>? BeforeListing { get; set; }

        public async Task<IReadOnlyList<PostRequest>> ListAsync(IReadOnlyCollection<string> states, DateTimeOffset? since, CancellationToken cancellationToken)
        {
            if (BeforeListing is { } interruption)
            {
                BeforeListing = null;
                await interruption();
            }
            return await inner.ListAsync(states, since, cancellationToken);
        }

        public Task PrepareAsync(CancellationToken cancellationToken) => inner.PrepareAsync(cancellationToken);
        public Task<IAsyncDisposable?> TakeTurnAsync(CancellationToken cancellationToken) => inner.TakeTurnAsync(cancellationToken);
        public Task AddAsync(PostRequest request, CancellationToken cancellationToken) => inner.AddAsync(request, cancellationToken);
        public Task<PostRequest?> GetAsync(Guid id, CancellationToken cancellationToken) => inner.GetAsync(id, cancellationToken);
        public Task<PostRequest?> RepeatAsync(string fingerprint, DateTimeOffset sentSince, CancellationToken cancellationToken) =>
            inner.RepeatAsync(fingerprint, sentSince, cancellationToken);
        public Task<IReadOnlyList<PostRequest>> ByUrlAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken) =>
            inner.ByUrlAsync(urls, cancellationToken);
        public Task<bool> UpdateAsync(PostRequest request, string expectedState, CancellationToken cancellationToken) =>
            inner.UpdateAsync(request, expectedState, cancellationToken);
    }

    [Fact]
    public async Task A_request_sent_while_its_answer_is_being_worked_out_is_answered_as_sent()
    {
        var interrupted = new InterruptedStore(store);
        var options = new PostingOptions { AnswerWait = TimeSpan.FromSeconds(5) };
        options.Accounts["bluesky"] = new AccountOptions { Platform = "bluesky", Handle = "projecteuthyna.com", Id = "did:plc:us" };
        var waiting = new Outbox(
            interrupted, [platform], images, new NoCards(), Options.Create(options), Options.Create(new RecordOptions()),
            clock, NullLogger<Outbox>.Instance);
        var like = await waiting.SubmitActAsync(PostRequest.Like, Us, "https://bsky.app/profile/rep.example.com/post/3a", Ct);
        // The sender gets to it after the answer has read it as waiting, and before it reads what is open.
        interrupted.BeforeListing = async () =>
        {
            while (await outbox.RunOnceAsync(Ct))
            {
            }
        };

        var answered = await waiting.AnswerAsync(like, Ct);

        Assert.Equal(PostRequest.Sent, answered.State);
    }

    [Fact]
    public async Task A_post_of_our_own_goes_at_once()
    {
        var first = await Ask("A bill moved.", link: "https://projecteuthyna.com/stories/a-made-up-story");
        var second = await Ask("Another bill moved.");

        await Run();

        Assert.Equal(PostRequest.Sent, (await Now(first)).State);
        Assert.Equal(PostRequest.Sent, (await Now(second)).State);
        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/post/3sent1", (await Now(first)).Url);
        Assert.Equal(new PostAbout(Story: "a-made-up-story"), first.About);
        Assert.False(first.Outreach);
    }

    [Fact]
    public async Task What_is_aimed_at_other_accounts_goes_five_minutes_apart()
    {
        var first = await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        var second = await Ask("Two.", replyTo: "https://bsky.app/profile/rep.example.com/post/3b");
        var third = await Ask("Thanks @rep for the text.");
        var ours = await Ask("And a post of our own, which doesn't wait.");

        await Run();
        Assert.Equal(PostRequest.Sent, (await Now(first)).State);
        Assert.Equal(PostRequest.Sent, (await Now(ours)).State);
        Assert.Equal(PostRequest.Waiting, (await Now(second)).State);
        var view = await outbox.ViewAsync(await Now(third), Ct);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(10), view.Expected);
        Assert.Equal(1, view.Behind);

        clock.Pass(TimeSpan.FromMinutes(4));
        Assert.Equal(0, await Run());

        clock.Pass(TimeSpan.FromMinutes(1));
        await Run();
        Assert.Equal(PostRequest.Sent, (await Now(second)).State);
        Assert.Equal(PostRequest.Waiting, (await Now(third)).State);

        clock.Pass(TimeSpan.FromMinutes(5));
        await Run();
        Assert.Equal(PostRequest.Sent, (await Now(third)).State);
    }

    [Fact]
    public async Task Checking_says_when_a_post_would_go_out_and_sends_nothing()
    {
        await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        await Run();

        var reply = await outbox.CheckAsync(Draft("Two.", replyTo: "https://bsky.app/profile/rep.example.com/post/3b"), null, Ct);
        var ours = await outbox.CheckAsync(Draft("Ours."), null, Ct);

        Assert.True(reply.Ok);
        Assert.True(reply.Outreach);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), reply.Expected);
        Assert.Null(ours.Expected);
        Assert.Single(platform.Sent);
    }

    [Fact]
    public async Task A_post_with_a_problem_is_refused_whole_and_nothing_is_kept()
    {
        var check = await outbox.CheckAsync(new PostDraft(
            Us, "", "http://not-https.example.com/x", [new ImageRef(Guid.NewGuid(), "v1")], "https://bsky.app/profile/x/post/gone", null), null, Ct);
        var refused = await Assert.ThrowsAsync<CheckProblem>(() => Ask(new string('a', 301)));
        var unknown = await Assert.ThrowsAsync<CheckProblem>(() => outbox.SubmitAsync(new PostDraft("mastodon:us", "Hi", null, null, null, null), null, Ct));

        Assert.False(check.Ok);
        Assert.Contains(check.Problems, p => p.Contains("https URL", StringComparison.Ordinal));
        Assert.Contains(check.Problems, p => p.Contains("reply_to: There is no post", StringComparison.Ordinal));
        Assert.Contains(check.Problems, p => p.StartsWith("Image ", StringComparison.Ordinal));
        Assert.StartsWith("Nothing was sent.", refused.Message);
        Assert.Contains("They are: bluesky:projecteuthyna.com", unknown.Message);
        Assert.Empty(await store.ListAsync([PostRequest.Waiting], null, Ct));
    }

    [Fact]
    public async Task An_image_is_posted_only_at_the_version_that_was_looked_at()
    {
        var made = await images.MakeAsync(Guid.NewGuid(), new Social.Images.NewImage(null, "A made-up headline.", null, null, "The words.", null, null), Ct);

        var stale = await outbox.CheckAsync(new PostDraft(Us, "Look.", null, [new ImageRef(made.Image, "an-older-version")], null, null), null, Ct);
        var current = await outbox.CheckAsync(new PostDraft(Us, "Look.", null, [new ImageRef(made.Image, made.Version!)], null, null), null, Ct);
        var both = await outbox.CheckAsync(new PostDraft(Us, "Look.", "https://projecteuthyna.com/x", [new ImageRef(made.Image, made.Version!)], null, null), null, Ct);

        Assert.Contains("has been revised since", Assert.Single(stale.Problems));
        Assert.True(current.Ok);
        Assert.Equal("The words.", Assert.Single(current.Images).Alt);
        Assert.Contains("a link or images, not both", Assert.Single(both.Problems));
    }

    [Fact]
    public async Task The_same_request_twice_is_refused_the_second_time()
    {
        var first = await Ask("A bill moved.");
        var waiting = await Assert.ThrowsAsync<CheckProblem>(() => Ask("A bill moved."));
        await Run();
        var sent = await Assert.ThrowsAsync<CheckProblem>(() => Ask("A bill moved."));

        Assert.Contains($"the same as request {first.Id}, which is waiting", waiting.Message);
        Assert.Contains("went out a moment ago at https://bsky.app/", sent.Message);
        Assert.Single(platform.Sent);

        clock.Pass(TimeSpan.FromMinutes(11));
        await Ask("A bill moved.");
    }

    [Fact]
    public async Task A_waiting_request_can_be_withdrawn_and_a_sent_one_cannot()
    {
        var first = await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        var second = await Ask("Two.", replyTo: "https://bsky.app/profile/rep.example.com/post/3b");
        await Run();

        var withdrawn = await outbox.WithdrawAsync(second.Id, Ct);
        var tooLate = await Assert.ThrowsAsync<CheckProblem>(() => outbox.WithdrawAsync(first.Id, Ct));
        clock.Pass(TimeSpan.FromMinutes(10));
        await Run();

        Assert.Equal(PostRequest.Withdrawn, withdrawn.State);
        Assert.Contains("has already been sent", tooLate.Message);
        Assert.Single(platform.Sent);
    }

    [Fact]
    public async Task A_thread_is_asked_for_in_order_and_each_part_answers_the_one_before()
    {
        platform.Fail = _ => new PlatformBusy("Bluesky didn't answer.");
        var first = await Ask("One of three.");
        var second = await Ask("Two of three.", replyTo: first.Id.ToString());
        var third = await Ask("Three of three.", replyTo: second.Id.ToString());

        await Run();
        Assert.Equal(PostRequest.Waiting, (await Now(first)).State);
        Assert.Equal(first.Id, second.DependsOn);
        Assert.Empty(platform.Sent);

        platform.Fail = null;
        clock.Pass(TimeSpan.FromMinutes(1));
        await Run();

        Assert.Equal(3, platform.Sent.Count);
        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/post/3sent1", platform.Sent[1].ReplyTo!.Url);
        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/post/3sent2", platform.Sent[2].ReplyTo!.Url);
        Assert.Equal(PostRequest.Sent, (await Now(third)).State);
    }

    [Fact]
    public async Task A_reply_to_a_request_that_never_went_out_fails()
    {
        platform.Fail = _ => new PlatformBusy("Bluesky didn't answer.");
        var first = await Ask("One of two.");
        var second = await Ask("Two of two.", replyTo: first.Id.ToString());
        await Run();

        await outbox.WithdrawAsync(first.Id, Ct);
        platform.Fail = null;
        await Run();

        var failed = await Now(second);
        Assert.Equal(PostRequest.Failed, failed.State);
        Assert.Contains("was withdrawn, so there was nothing to answer", failed.Failure);
        Assert.Empty(platform.Sent);
    }

    [Fact]
    public async Task A_platform_that_does_not_answer_is_tried_again_and_the_post_fails_after_an_hour()
    {
        platform.Fail = _ => new PlatformBusy("Bluesky answered 502.");
        var request = await Ask("A bill moved.");

        await Run();
        var waiting = await Now(request);
        Assert.Equal(PostRequest.Waiting, waiting.State);
        Assert.Equal(1, waiting.Attempts);
        Assert.Equal(clock.Now + TimeSpan.FromSeconds(30), waiting.NotBefore);
        Assert.Equal(0, await Run());

        clock.Pass(TimeSpan.FromMinutes(61));
        await Run();

        var failed = await Now(request);
        Assert.Equal(PostRequest.Failed, failed.State);
        Assert.Contains("couldn't be sent for 1 hour", failed.Failure);
        Assert.Contains("Bluesky answered 502.", failed.Failure);
    }

    [Fact]
    public async Task A_reply_that_waits_two_hours_lapses()
    {
        await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        platform.Fail = _ => new PlatformBusy("Bluesky didn't answer.");
        var late = await Ask("Two.", replyTo: "https://bsky.app/profile/rep.example.com/post/3b");

        clock.Pass(TimeSpan.FromHours(2));
        await Run();

        var (waiting, stopped) = await outbox.OutboxAsync(Ct);
        Assert.Equal(PostRequest.Lapsed, (await Now(late)).State);
        Assert.Contains(stopped, r => r.Id == late.Id && r.Failure!.Contains("waited too long", StringComparison.Ordinal));
        Assert.DoesNotContain(waiting, r => r.Id == late.Id);
    }

    [Fact]
    public async Task A_refusal_and_a_failed_sign_in_fail_the_request_with_the_reason()
    {
        platform.Fail = post => post.Text == "Refused." ? new PlatformRefused("Bluesky refused it: no.") : new SignInFailed("Bluesky didn't accept our app password.");
        var refused = await Ask("Refused.");
        var signedOut = await Ask("Signed out.");

        await Run();

        Assert.Equal((PostRequest.Failed, "Bluesky refused it: no."), ((await Now(refused)).State, (await Now(refused)).Failure));
        Assert.Equal((PostRequest.Failed, "Bluesky didn't accept our app password."), ((await Now(signedOut)).State, (await Now(signedOut)).Failure));
    }

    [Fact]
    public async Task A_post_that_may_have_gone_out_is_never_sent_again()
    {
        platform.Fail = _ => new OutcomeUnknown("Bluesky was cut off while the post was being made, so it may or may not have gone out.");
        var request = await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        var next = await Ask("Two.", replyTo: "https://bsky.app/profile/rep.example.com/post/3b");

        await Run();
        platform.Fail = null;
        clock.Pass(TimeSpan.FromMinutes(1));
        await Run();

        var unknown = await Now(request);
        Assert.Equal(PostRequest.Failed, unknown.State);
        Assert.True(unknown.MayHaveGoneOut);
        Assert.Contains("Look at our_posts before asking for it again", unknown.Failure);
        // It may be out there, so the next one keeps its distance from it.
        Assert.Equal(PostRequest.Waiting, (await Now(next)).State);
        Assert.Empty(platform.Sent);
    }

    [Fact]
    public async Task A_request_cut_off_by_a_restart_fails_as_one_that_may_have_gone_out()
    {
        var request = await Ask("A bill moved.");
        await store.UpdateAsync(request with { State = PostRequest.Sending, SendingAt = clock.Now }, PostRequest.Waiting, Ct);

        clock.Pass(TimeSpan.FromMinutes(1));
        await Run();
        Assert.Equal(PostRequest.Sending, (await Now(request)).State);

        clock.Pass(TimeSpan.FromMinutes(5));
        await Run();

        var cut = await Now(request);
        Assert.Equal(PostRequest.Failed, cut.State);
        Assert.True(cut.MayHaveGoneOut);
        Assert.Empty(platform.Sent);
    }

    [Fact]
    public async Task Only_one_sender_has_the_turn()
    {
        await Ask("A bill moved.");

        await using (var turn = await store.TakeTurnAsync(Ct))
        {
            Assert.NotNull(turn);
            Assert.False(await outbox.RunOnceAsync(Ct));
            Assert.Empty(platform.Sent);
        }

        Assert.True(await outbox.RunOnceAsync(Ct));
        Assert.Single(platform.Sent);
    }

    [Fact]
    public async Task A_like_goes_at_once_and_a_follow_waits_its_turn_with_the_replies()
    {
        var reply = await Ask("One.", replyTo: "https://bsky.app/profile/rep.example.com/post/3a");
        var follow = await outbox.SubmitActAsync(PostRequest.Follow, Us, "rep.example.com", Ct);
        var like = await outbox.SubmitActAsync(PostRequest.Like, Us, "https://bsky.app/profile/rep.example.com/post/3a", Ct);

        await Run();

        Assert.Equal(PostRequest.Sent, (await Now(reply)).State);
        Assert.Equal(PostRequest.Sent, (await Now(like)).State);
        Assert.Equal(PostRequest.Waiting, (await Now(follow)).State);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), (await outbox.ViewAsync(await Now(follow), Ct)).Expected);

        clock.Pass(TimeSpan.FromMinutes(5));
        await Run();

        Assert.Equal(PostRequest.Sent, (await Now(follow)).State);
        Assert.Equal([("like", "https://bsky.app/profile/rep.example.com/post/3a"), ("follow", "https://bsky.app/profile/rep.example.com")], platform.Acts);
        Assert.Single(platform.Sent);
    }

    [Fact]
    public async Task A_repost_is_refused_where_the_account_cannot_and_a_follow_lapses_after_a_day()
    {
        var refused = await Assert.ThrowsAsync<CheckProblem>(
            () => outbox.SubmitActAsync(PostRequest.Repost, Us, "https://bsky.app/profile/rep.example.com/post/3a", Ct));
        Assert.Contains("a repost isn't something the service can do on bluesky yet", refused.Message);

        platform.FailActs = new PlatformBusy("Bluesky didn't answer.");
        var follow = await outbox.SubmitActAsync(PostRequest.Follow, Us, "rep.example.com", Ct);
        await Run();
        Assert.Equal(PostRequest.Waiting, (await Now(follow)).State);

        clock.Pass(TimeSpan.FromHours(23));
        await Run();
        Assert.Equal(PostRequest.Waiting, (await Now(follow)).State);

        clock.Pass(TimeSpan.FromHours(1));
        await Run();
        Assert.Equal(PostRequest.Lapsed, (await Now(follow)).State);
        Assert.Empty(platform.Acts);
    }

    [Fact]
    public async Task A_like_that_may_have_been_made_is_not_made_again()
    {
        platform.FailActs = new OutcomeUnknown("Bluesky was cut off.");
        var like = await outbox.SubmitActAsync(PostRequest.Like, Us, "https://bsky.app/profile/rep.example.com/post/3a", Ct);

        await Run();
        clock.Pass(TimeSpan.FromHours(1));
        platform.FailActs = null;
        await Run();

        var now = await Now(like);
        Assert.Equal(PostRequest.Failed, now.State);
        Assert.True(now.MayHaveGoneOut);
        Assert.Empty(platform.Acts);
    }
}
