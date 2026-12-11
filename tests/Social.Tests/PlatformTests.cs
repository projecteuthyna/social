using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Commissioning;
using Social.Posting;
using Social.Posting.Platforms;
using Xunit;

namespace Social.Tests;

/// <summary>The three platforms' clients, against stand-ins that behave as their contracts say.</summary>
public sealed class PlatformTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Account Bsky = new(
        "bluesky:projecteuthyna.com", "bluesky", "projecteuthyna.com", "https://bsky.app/profile/projecteuthyna.com",
        "did:plc:us", "", "bluesky-secret");
    private static readonly Account Page = new(
        "facebook:projecteuthyna", "facebook", "projecteuthyna", "https://www.facebook.com/projecteuthyna",
        "1434627783059383", "", "facebook-secret");
    private static readonly Account Profile = new(
        "threads:projecteuthyna", "threads", "projecteuthyna", "https://www.threads.com/@projecteuthyna",
        "40675051482079013", "", "threads-secret");

    private const string Story = "https://projecteuthyna.com/stories/a-made-up-story";

    private readonly FakeWorld world = new();
    private readonly FakeSecrets secrets = new();
    private readonly Clock clock = new(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero));
    private readonly IOptions<PostingOptions> options = Options.Create(new PostingOptions());
    private readonly IOptions<RecordOptions> record = Options.Create(new RecordOptions());

    public PlatformTests()
    {
        secrets.Secrets["bluesky-secret"] = new("made-up-app-password", clock.Now);
        secrets.Secrets["facebook-secret"] = new("made-up-system-user-token", clock.Now);
        secrets.Secrets["threads-secret"] = new("made-up-threads-token", clock.Now);
        world.Handles["projecteuthyna.com"] = "did:plc:us";
        world.Handles["rep.example.com"] = "did:plc:rep";
        world.Pages[Story] = FakeWorld.Page("A made-up story", image: "https://projecteuthyna.com/cards/made-up.png");
        world.Pictures["https://projecteuthyna.com/cards/made-up.png"] = new byte[2048];
    }

    private Bluesky Bluesky() => new(new Clients(world), secrets, new LinkCards(new Clients(world)), options, record, clock);
    private Facebook Facebook() => new(new Clients(world), secrets, options, record);
    private Threads Threads() => new(new Clients(world), secrets, options, record, clock);

    private async Task<CheckInput> Input(Account account, string text, string? link = null, TargetPost? replyTo = null, TargetPost? quote = null)
    {
        LinkCard? card = null;
        string? problem = null;
        if (link is not null)
        {
            try
            {
                card = await new LinkCards(new Clients(world)).ReadAsync(link, Ct);
            }
            catch (CheckProblem e)
            {
                problem = e.Message;
            }
        }
        return new CheckInput(account, text, link, [], replyTo, quote, card, problem);
    }

    private static Prepared Ready(PlatformCheck check, TargetPost? replyTo = null, TargetPost? quote = null, IReadOnlyList<PreparedImage>? images = null) =>
        new(check.Text, check.Link, images ?? [], replyTo, quote, check.Topic, check.MentionIds);

    // Text.

    [Fact]
    public void A_link_to_our_site_is_tagged_once_and_no_other_link_is()
    {
        string[] ours = ["projecteuthyna.com", "www.projecteuthyna.com"];

        Assert.Equal(Story + "?via=bsky", PostText.Tagged(Story, "bsky", ours));
        Assert.Equal(Story + "?page=2&via=bsky", PostText.Tagged(Story + "?page=2", "bsky", ours));
        Assert.Equal(Story + "?via=threads", PostText.Tagged(Story + "?via=threads", "bsky", ours));
        Assert.Equal("https://www.congress.gov/bill/1", PostText.Tagged("https://www.congress.gov/bill/1", "bsky", ours));
    }

    [Fact]
    public void A_link_has_to_be_https_and_public()
    {
        Assert.Null(PostText.LinkProblem(Story));
        Assert.NotNull(PostText.LinkProblem("http://projecteuthyna.com/x"));
        Assert.NotNull(PostText.LinkProblem("https://localhost/x"));
        Assert.NotNull(PostText.LinkProblem("https://10.0.0.4/x"));
        Assert.NotNull(PostText.LinkProblem("a story"));
    }

    [Fact]
    public void A_page_card_is_read_whatever_order_its_tags_are_written_in()
    {
        var og = LinkCards.Parse(FakeWorld.Page("Votes &amp; vetoes", "Made up.", "/cards/a.png"));

        Assert.Equal("Votes & vetoes", og["title"]);
        Assert.Equal("Made up.", og["description"]);
        Assert.Equal("/cards/a.png", og["image"]);
    }

    // Bluesky.

    [Fact]
    public async Task Bluesky_places_links_tags_and_mentions_by_byte_and_not_by_character()
    {
        var bluesky = Bluesky();
        var text = "Café vote 🗳️ today, @rep.example.com: see https://projecteuthyna.com/x. #Congress";

        var check = await bluesky.CheckAsync(await Input(Bsky, text), Ct);
        Assert.Empty(check.Problems);
        Assert.True(check.Outreach);
        Assert.Equal(["#Congress"], check.Tags);
        await bluesky.SendAsync(Bsky, Ready(check), Ct);

        var sent = Assert.Single(world.BlueskyRecords);
        var bytes = Encoding.UTF8.GetBytes(text);
        string Shown(JsonNode facet) => Encoding.UTF8.GetString(
            bytes, facet["index"]!["byteStart"]!.GetValue<int>(),
            facet["index"]!["byteEnd"]!.GetValue<int>() - facet["index"]!["byteStart"]!.GetValue<int>());
        var facets = sent["facets"]!.AsArray().ToDictionary(f => f!["features"]![0]!["$type"]!.GetValue<string>(), f => f!);
        Assert.Equal("https://projecteuthyna.com/x", Shown(facets["app.bsky.richtext.facet#link"]));
        Assert.Equal("https://projecteuthyna.com/x?via=bsky", facets["app.bsky.richtext.facet#link"]["features"]![0]!["uri"]!.GetValue<string>());
        Assert.Equal("#Congress", Shown(facets["app.bsky.richtext.facet#tag"]));
        Assert.Equal("@rep.example.com", Shown(facets["app.bsky.richtext.facet#mention"]));
        Assert.Equal("did:plc:rep", facets["app.bsky.richtext.facet#mention"]["features"]![0]!["did"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bluesky_builds_the_links_card_itself_and_uploads_its_picture()
    {
        var bluesky = Bluesky();

        var check = await bluesky.CheckAsync(await Input(Bsky, "A bill moved.", Story), Ct);
        Assert.Empty(check.Problems);
        Assert.False(check.Outreach);
        var sent = await bluesky.SendAsync(Bsky, Ready(check), Ct);

        var external = Assert.Single(world.BlueskyRecords)["embed"]!["external"]!;
        Assert.Equal(Story + "?via=bsky", external["uri"]!.GetValue<string>());
        Assert.Equal("A made-up story", external["title"]!.GetValue<string>());
        Assert.Equal("blob-1", external["thumb"]!["ref"]!["$link"]!.GetValue<string>());
        Assert.Equal([2048], world.BlueskyBlobs);
        Assert.StartsWith("https://bsky.app/profile/projecteuthyna.com/post/3made", sent.Url);
    }

    [Fact]
    public async Task Bluesky_refuses_what_it_cannot_show()
    {
        var bluesky = Bluesky();

        var tooLong = await bluesky.CheckAsync(await Input(Bsky, new string('a', 301)), Ct);
        var unknown = await bluesky.CheckAsync(await Input(Bsky, "Thanks @nobody.example.com"), Ct);
        var noCard = await bluesky.CheckAsync(await Input(Bsky, "Read this.", "https://projecteuthyna.com/no-such-page"), Ct);
        // 300 of the reader's characters, each of them several code units.
        var fits = await bluesky.CheckAsync(await Input(Bsky, string.Concat(Enumerable.Repeat("🗳️", 300))), Ct);

        Assert.Contains("Shorten it by 1", Assert.Single(tooLong.Problems));
        Assert.Contains("@nobody.example.com is not a Bluesky handle", Assert.Single(unknown.Problems));
        Assert.Equal([new MentionSeen("@nobody.example.com", false)], unknown.Mentions);
        Assert.Contains("put the URL in the text", Assert.Single(noCard.Problems));
        Assert.Empty(fits.Problems);
    }

    [Fact]
    public async Task A_Bluesky_reply_sits_under_the_threads_root_and_a_reply_to_someone_else_is_outreach()
    {
        var bluesky = Bluesky();
        world.AddBlueskyPost("rep.example.com", "3root", "Where it started.");
        var parentUrl = world.AddBlueskyPost("rep.example.com", "3parent", "A made-up reply.", new JsonObject
        {
            ["root"] = new JsonObject { ["uri"] = "at://did:plc:rep/app.bsky.feed.post/3root", ["cid"] = "cid-3root" },
            ["parent"] = new JsonObject { ["uri"] = "at://did:plc:rep/app.bsky.feed.post/3root", ["cid"] = "cid-3root" },
        });

        var parent = await bluesky.FindPostAsync(Bsky, parentUrl, Ct);
        var check = await bluesky.CheckAsync(await Input(Bsky, "The record has the vote.", replyTo: parent), Ct);
        await bluesky.SendAsync(Bsky, Ready(check, replyTo: parent), Ct);

        Assert.False(parent.Ours);
        Assert.Equal("@rep.example.com", parent.Author);
        Assert.True(check.Outreach);
        var reply = Assert.Single(world.BlueskyRecords)["reply"]!;
        Assert.Equal("at://did:plc:rep/app.bsky.feed.post/3root", reply["root"]!["uri"]!.GetValue<string>());
        Assert.Equal("at://did:plc:rep/app.bsky.feed.post/3parent", reply["parent"]!["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_Bluesky_quote_with_a_link_shows_both()
    {
        var bluesky = Bluesky();
        var quoted = await bluesky.FindPostAsync(Bsky, world.AddBlueskyPost("rep.example.com", "3said", "A made-up claim."), Ct);

        var check = await bluesky.CheckAsync(await Input(Bsky, "What the bill says.", Story, quote: quoted), Ct);
        await bluesky.SendAsync(Bsky, Ready(check, quote: quoted), Ct);

        var embed = Assert.Single(world.BlueskyRecords)["embed"]!;
        Assert.Equal("app.bsky.embed.recordWithMedia", embed["$type"]!.GetValue<string>());
        Assert.Equal("at://did:plc:rep/app.bsky.feed.post/3said", embed["record"]!["record"]!["uri"]!.GetValue<string>());
        Assert.Equal("A made-up story", embed["media"]!["external"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_post_that_is_not_there_cannot_be_answered()
    {
        var bluesky = Bluesky();

        var gone = await Assert.ThrowsAsync<CheckProblem>(() =>
            bluesky.FindPostAsync(Bsky, "https://bsky.app/profile/rep.example.com/post/3gone", Ct));
        var notAUrl = await Assert.ThrowsAsync<CheckProblem>(() => bluesky.FindPostAsync(Bsky, "the one from Tuesday", Ct));

        Assert.Contains("deleted, or the account blocks us", gone.Message);
        Assert.Contains("is named by its URL", notAUrl.Message);
    }

    [Fact]
    public async Task Bluesky_keeps_one_session_and_renews_it_when_it_expires()
    {
        var bluesky = Bluesky();
        var check = await bluesky.CheckAsync(await Input(Bsky, "One."), Ct);

        await bluesky.SendAsync(Bsky, Ready(check), Ct);
        await bluesky.SendAsync(Bsky, Ready(check) with { Text = "Two." }, Ct);
        Assert.Equal(1, world.BlueskySessions);
        Assert.Equal(["bluesky-secret"], secrets.Reads);

        world.ExpireBlueskySessionOnce = true;
        await bluesky.SendAsync(Bsky, Ready(check) with { Text = "Three." }, Ct);

        Assert.Equal(2, world.BlueskySessions);
        Assert.Equal(["bluesky-secret"], secrets.Reads);
        Assert.Equal(3, world.BlueskyRecords.Count);
    }

    [Fact]
    public async Task Bluesky_sorts_its_failures_into_what_the_sender_does_about_them()
    {
        var bluesky = Bluesky();
        var post = Ready(await bluesky.CheckAsync(await Input(Bsky, "One."), Ct));

        world.OnBlueskyCreate = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        await Assert.ThrowsAsync<PlatformBusy>(() => bluesky.SendAsync(Bsky, post, Ct));

        world.OnBlueskyCreate = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"InvalidRequest","message":"Record text is not allowed"}"""),
        };
        var refused = await Assert.ThrowsAsync<PlatformRefused>(() => bluesky.SendAsync(Bsky, post, Ct));
        Assert.Contains("Record text is not allowed", refused.Message);

        // Cut off in the one call that posts: nobody can say whether it went out.
        world.OnBlueskyCreate = () => throw new HttpRequestException("connection reset");
        await Assert.ThrowsAsync<OutcomeUnknown>(() => bluesky.SendAsync(Bsky, post, Ct));

        secrets.Secrets["bluesky-secret"] = new("a-revoked-password", clock.Now);
        await Assert.ThrowsAsync<SignInFailed>(() => new Bluesky(
            new Clients(world), secrets, new LinkCards(new Clients(world)), options, record, clock).SendAsync(Bsky, post, Ct));
    }

    [Fact]
    public async Task Bluesky_reads_our_posts_with_their_counts_and_leaves_out_reposts()
    {
        world.BlueskyFeed.Add(new JsonObject
        {
            ["post"] = new JsonObject
            {
                ["uri"] = "at://did:plc:us/app.bsky.feed.post/3ours", ["author"] = new JsonObject { ["did"] = "did:plc:us" },
                ["record"] = new JsonObject { ["text"] = "A made-up post.", ["createdAt"] = "2026-12-10T14:00:00.000Z" },
                ["embed"] = new JsonObject { ["external"] = new JsonObject { ["uri"] = Story + "?via=bsky" } },
                ["likeCount"] = 4, ["replyCount"] = 1, ["repostCount"] = 2, ["quoteCount"] = 0,
            },
        });
        world.BlueskyFeed.Add(new JsonObject
        {
            ["reason"] = new JsonObject { ["$type"] = "app.bsky.feed.defs#reasonRepost" },
            ["post"] = new JsonObject { ["uri"] = "at://did:plc:rep/app.bsky.feed.post/3theirs", ["author"] = new JsonObject { ["did"] = "did:plc:rep" } },
        });

        var post = Assert.Single(await Bluesky().RecentAsync(Bsky, 10, Ct));

        Assert.Equal("https://bsky.app/profile/projecteuthyna.com/post/3ours", post.Url);
        Assert.Equal(Story + "?via=bsky", post.Link);
        Assert.Equal(new PostCounts(4, 1, 2, 0), post.Counts);
    }

    // Facebook.

    [Fact]
    public async Task Facebook_posts_as_the_Page_with_the_link_tagged()
    {
        var facebook = Facebook();

        var check = await facebook.CheckAsync(await Input(Page, "A bill moved.", Story), Ct);
        var sent = await facebook.SendAsync(Page, Ready(check), Ct);

        var post = Assert.Single(world.FacebookPosts);
        Assert.Equal("A bill moved.", post["message"]);
        Assert.Equal(Story + "?via=facebook", post["link"]);
        Assert.StartsWith("https://www.facebook.com/projecteuthyna/posts/", sent.Url);
        // The stored token is only ever exchanged; the Page's token does the posting, and neither is in a URL.
        Assert.Contains(world.Calls, c => c.Url.EndsWith("/feed", StringComparison.Ordinal) && c.Authorization == "Bearer made-up-page-token");
        Assert.DoesNotContain(world.Calls, c => c.Url.Contains("token=", StringComparison.Ordinal) || c.Url.Contains("-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Facebook_posts_an_image_with_its_alt_text()
    {
        var facebook = Facebook();
        var image = new PreparedImage(Guid.NewGuid(), "v1", "https://projecteuthyna.com/share/a.png", "00", "The words: A made-up headline.", 1200, 630, 4000);

        var check = await facebook.CheckAsync(await Input(Page, "In one picture."), Ct);
        await facebook.SendAsync(Page, Ready(check, images: [image]), Ct);

        var photo = Assert.Single(world.FacebookPhotos);
        Assert.Equal("https://projecteuthyna.com/share/a.png", photo["url"]);
        Assert.Equal("In one picture.", photo["caption"]);
        Assert.Equal("The words: A made-up headline.", photo["alt_text_custom"]);
    }

    [Fact]
    public async Task A_token_Facebook_no_longer_takes_is_a_sign_in_failure()
    {
        secrets.Secrets["facebook-secret"] = new("a-revoked-token", clock.Now);
        var facebook = Facebook();
        var check = await facebook.CheckAsync(await Input(Page, "A bill moved."), Ct);

        var failed = await Assert.ThrowsAsync<SignInFailed>(() => facebook.SendAsync(Page, Ready(check), Ct));

        Assert.Contains("generate a new one", failed.Message);
        Assert.Empty(world.FacebookPosts);
    }

    // Threads.

    [Theory]
    [InlineData("A bill moved. #Congress", "A bill moved.", "Congress")]
    [InlineData("#Congress moved a bill.", "moved a bill.", "Congress")]
    [InlineData("A #Congress bill and a #Senate vote.", "A bill and a #Senate vote.", "Congress")]
    [InlineData("No tag here.", "No tag here.", null)]
    public void On_Threads_the_first_hashtag_becomes_the_topic_and_leaves_the_text(string typed, string text, string? topic)
    {
        Assert.Equal((text, topic), Social.Posting.Platforms.Threads.SplitTopic(typed));
    }

    [Fact]
    public async Task Threads_makes_the_post_then_publishes_it()
    {
        var threads = Threads();

        var check = await threads.CheckAsync(await Input(Profile, "A bill moved. #Congress", Story), Ct);
        Assert.Empty(check.Problems);
        Assert.Equal("A bill moved.", check.Text);
        var sent = await threads.SendAsync(Profile, Ready(check), Ct);

        var container = Assert.Single(world.ThreadsContainers);
        Assert.Equal("TEXT", container["media_type"]);
        Assert.Equal("A bill moved.", container["text"]);
        Assert.Equal("Congress", container["topic_tag"]);
        Assert.Equal(Story + "?via=threads", container["link_attachment"]);
        Assert.Equal(["container1"], world.ThreadsPublished);
        Assert.Equal("https://www.threads.com/@projecteuthyna/post/thread1", sent.Url);
    }

    [Fact]
    public async Task A_Threads_reply_goes_under_one_of_our_own_posts()
    {
        var threads = Threads();
        world.ThreadsOwn.Add(new JsonObject
        {
            ["id"] = "18001", ["permalink"] = "https://www.threads.net/@projecteuthyna/post/DAbc123", ["text"] = "A made-up post.",
        });

        var ours = await threads.FindPostAsync(Profile, "https://www.threads.com/@projecteuthyna/post/DAbc123", Ct);
        var theirs = await Assert.ThrowsAsync<CheckProblem>(() =>
            threads.FindPostAsync(Profile, "https://www.threads.com/@someone/post/DXyz789", Ct));
        var check = await threads.CheckAsync(await Input(Profile, "And one more thing.", replyTo: ours), Ct);
        await threads.SendAsync(Profile, Ready(check, replyTo: ours), Ct);

        Assert.True(ours.Ours);
        Assert.Contains("under one of our own posts", theirs.Message);
        Assert.False(check.Outreach);
        Assert.Equal("18001", Assert.Single(world.ThreadsContainers)["reply_to_id"]);
    }

    [Fact]
    public async Task The_Threads_token_is_read_for_every_post_and_refreshed_once_it_is_a_day_old()
    {
        var threads = Threads();
        var post = Ready(await threads.CheckAsync(await Input(Profile, "One."), Ct));

        await threads.SendAsync(Profile, post, Ct);
        Assert.Equal(0, world.ThreadsRefreshes);
        Assert.Equal("made-up-threads-token", secrets.Secrets["threads-secret"].Value);

        clock.Pass(TimeSpan.FromHours(25));
        await threads.SendAsync(Profile, post with { Text = "Two." }, Ct);

        Assert.Equal(1, world.ThreadsRefreshes);
        Assert.Equal("made-up-threads-token-2", secrets.Secrets["threads-secret"].Value);
        Assert.Equal(2, secrets.Reads.Count);
        Assert.Contains(world.Calls, c => c.Url.EndsWith("me/threads_publish", StringComparison.Ordinal) && c.Authorization == "Bearer made-up-threads-token-2");
    }

    [Fact]
    public async Task A_mention_on_Threads_is_outreach_and_is_not_something_the_service_can_check()
    {
        var check = await Threads().CheckAsync(await Input(Profile, "Thanks @someone for the bill text."), Ct);

        Assert.True(check.Outreach);
        Assert.Equal([new MentionSeen("@someone", true)], check.Mentions);
        Assert.Contains("can't check that the account exists", Assert.Single(check.Warnings));
    }

    [Fact]
    public async Task Bluesky_likes_and_reposts_a_post_by_its_strong_reference()
    {
        var bluesky = Bluesky();
        var url = world.AddBlueskyPost("rep.example.com", "3theirs", "A made-up post.");
        var post = await bluesky.FindPostAsync(Bsky, url, Ct);

        var liked = await bluesky.ActAsync(Bsky, PostRequest.Like, post, Ct);
        await bluesky.ActAsync(Bsky, PostRequest.Repost, post, Ct);

        Assert.Equal(url, liked.Url);
        var uri = "at://did:plc:rep/app.bsky.feed.post/3theirs";
        Assert.Equal(world.BlueskyActs[("app.bsky.feed.like", uri)], liked.Ref["uri"]!.GetValue<string>());
        Assert.True(world.BlueskyActs.ContainsKey(("app.bsky.feed.repost", uri)));
    }

    [Fact]
    public async Task Bluesky_leaves_alone_what_is_already_done()
    {
        var bluesky = Bluesky();
        var post = await bluesky.FindPostAsync(Bsky, world.AddBlueskyPost("rep.example.com", "3once", "A made-up post."), Ct);
        var who = await bluesky.FindAccountAsync(Bsky, "rep.example.com", Ct);
        var first = await bluesky.ActAsync(Bsky, PostRequest.Like, post, Ct);
        var followed = await bluesky.ActAsync(Bsky, PostRequest.Follow, who, Ct);
        var made = world.Calls.Count(c => c.Url.EndsWith("createRecord", StringComparison.Ordinal));

        var again = await bluesky.ActAsync(Bsky, PostRequest.Like, post, Ct);
        var followedAgain = await bluesky.ActAsync(Bsky, PostRequest.Follow, who, Ct);

        Assert.Equal(made, world.Calls.Count(c => c.Url.EndsWith("createRecord", StringComparison.Ordinal)));
        Assert.Equal(first.Ref["uri"]!.GetValue<string>(), again.Ref["uri"]!.GetValue<string>());
        Assert.Equal(followed.Ref["uri"]!.GetValue<string>(), followedAgain.Ref["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bluesky_acts_even_when_it_will_not_say_what_we_have_done()
    {
        world.BlueskyHidesViewer = true;
        var bluesky = Bluesky();
        var who = await bluesky.FindAccountAsync(Bsky, "https://bsky.app/profile/rep.example.com", Ct);

        var followed = await bluesky.ActAsync(Bsky, PostRequest.Follow, who, Ct);

        Assert.Equal("https://bsky.app/profile/rep.example.com", followed.Url);
        Assert.Equal("@rep.example.com", who.Author);
        Assert.False(who.Ours);
        Assert.True(world.BlueskyActs.ContainsKey(("app.bsky.graph.follow", "did:plc:rep")));
    }

    [Fact]
    public async Task Bluesky_finds_an_account_by_handle_url_or_did_and_refuses_what_is_none()
    {
        var bluesky = Bluesky();

        Assert.Equal("did:plc:rep", (await bluesky.FindAccountAsync(Bsky, "@rep.example.com", Ct)).Ref["did"]!.GetValue<string>());
        Assert.Equal("@rep.example.com", (await bluesky.FindAccountAsync(Bsky, "did:plc:rep", Ct)).Author);
        Assert.True((await bluesky.FindAccountAsync(Bsky, "projecteuthyna.com", Ct)).Ours);
        Assert.Contains("is neither", (await Assert.ThrowsAsync<CheckProblem>(() => bluesky.FindAccountAsync(Bsky, "the congressman", Ct))).Message);
        Assert.Contains("knows no account", (await Assert.ThrowsAsync<CheckProblem>(() => bluesky.FindAccountAsync(Bsky, "@nobody.example.com", Ct))).Message);
    }

    [Fact]
    public async Task A_like_cut_off_is_of_unknown_outcome()
    {
        var bluesky = Bluesky();
        var post = await bluesky.FindPostAsync(Bsky, world.AddBlueskyPost("rep.example.com", "3cut", "A made-up post."), Ct);
        world.OnBlueskyCreate = () => throw new HttpRequestException("cut off");

        await Assert.ThrowsAsync<OutcomeUnknown>(() => bluesky.ActAsync(Bsky, PostRequest.Like, post, Ct));
    }
}
