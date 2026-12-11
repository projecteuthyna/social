using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Social.Tests;

/// <summary>The posting tools as an agent sees them, over stand-ins for the platforms.</summary>
public sealed class PostingToolsTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    private const string Read = "Social.Read";
    private const string Write = "Social.Posts.Write";
    private const string Bluesky = "bluesky:projecteuthyna.com";
    private const string Story = "https://projecteuthyna.com/stories/a-made-up-story";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<McpClient> Connect(string roles = $"{Read},{Write}")
    {
        factory.World.Handles["projecteuthyna.com"] = "did:plc:7zuwz6y53rxw5g3bm7qo4sgt";
        factory.World.Handles["rep.example.com"] = "did:plc:rep";
        factory.World.Pages[Story] = FakeWorld.Page("A made-up story", image: "https://projecteuthyna.com/cards/made-up.png");
        factory.World.Pictures["https://projecteuthyna.com/cards/made-up.png"] = new byte[2048];
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static Dictionary<string, object?> Arguments(object arguments) =>
        JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object?)a.Value);

    private static async Task<JsonElement> Call(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments), cancellationToken: Ct);
        Assert.False(result.IsError == true, Text(result));
        return result.StructuredContent!.Value;
    }

    private static async Task<string> Refused(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments), cancellationToken: Ct);
        Assert.True(result.IsError);
        return Text(result);
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task Each_role_shows_its_own_tools()
    {
        await using var reader = await Connect(Read);
        await using var poster = await Connect(Write);

        var reading = await reader.ListToolsAsync(cancellationToken: Ct);
        var posting = await poster.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(
            ["bills_that_moved", "check_post", "our_accounts", "our_outbox", "our_posts"],
            reading.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(reading, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.Equal(["check_post", "post", "withdraw"], posting.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(posting, t => Assert.NotNull(t.ProtocolTool.OutputSchema));
        // check_post takes exactly what post takes, so what was checked is what is asked for.
        string[] Takes(McpClientTool tool) => [.. tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order()];
        Assert.Equal(Takes(posting.Single(t => t.Name == "post")), Takes(posting.Single(t => t.Name == "check_post")));
        Assert.Equal(["account"], posting.Single(t => t.Name == "post").JsonSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task The_server_tells_an_agent_how_posting_works()
    {
        await using var client = await Connect();

        Assert.Contains("call our_outbox", client.ServerInstructions);
        Assert.Contains("waiting is not posted", client.ServerInstructions);
        Assert.DoesNotContain("Nothing here posts", client.ServerInstructions);
    }

    [Fact]
    public async Task Our_accounts_lists_each_account_with_its_platforms_rules()
    {
        await using var client = await Connect(Read);

        var accounts = (await Call(client, "our_accounts", new { })).GetProperty("accounts");

        Assert.Equal(
            ["bluesky:projecteuthyna.com", "facebook:projecteuthyna", "threads:projecteuthyna"],
            accounts.EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        var bluesky = accounts[0];
        Assert.Equal("@projecteuthyna.com", bluesky.GetProperty("handle").GetString());
        Assert.Equal(300, bluesky.GetProperty("maxLength").GetInt32());
        Assert.Equal(["link", "images", "reply", "quote"], bluesky.GetProperty("can").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(500, accounts[2].GetProperty("maxLength").GetInt32());
        // Nothing about where a credential is kept leaves the service.
        Assert.DoesNotContain("secret", accounts.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Checking_shows_the_post_as_it_would_go_out_and_sends_nothing()
    {
        await using var client = await Connect(Read);
        var before = factory.World.BlueskyRecords.Count;

        var result = await Call(client, "check_post", new { account = Bluesky, text = "A made-up bill moved today. #Congress", link = Story });

        var check = result.GetProperty("check");
        Assert.True(check.GetProperty("ok").GetBoolean());
        Assert.Equal(37, check.GetProperty("length").GetInt32());
        Assert.Equal(300, check.GetProperty("limit").GetInt32());
        Assert.Equal(Story + "?via=bsky", check.GetProperty("link").GetString());
        Assert.Equal("A made-up story", check.GetProperty("card").GetProperty("title").GetString());
        Assert.Equal("a-made-up-story", check.GetProperty("about").GetProperty("story").GetString());
        Assert.False(check.GetProperty("outreach").GetBoolean());
        Assert.Contains("Nothing was sent", result.GetProperty("next").GetString());
        Assert.Equal(before, factory.World.BlueskyRecords.Count);
    }

    [Fact]
    public async Task Checking_lists_every_problem_at_once()
    {
        await using var client = await Connect(Read);

        var check = (await Call(client, "check_post", new
        {
            account = Bluesky, text = new string('a', 310) + " @nobody.example.com", link = "https://projecteuthyna.com/no-such-page",
        })).GetProperty("check");

        Assert.False(check.GetProperty("ok").GetBoolean());
        var problems = check.GetProperty("problems").EnumerateArray().Select(p => p.GetString()!).ToList();
        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.Contains("Bluesky takes 300", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("@nobody.example.com is not a Bluesky handle", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("its card couldn't be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_post_of_our_own_comes_back_sent_with_its_url()
    {
        await using var client = await Connect();

        var result = await Call(client, "post", new { account = Bluesky, text = "A made-up bill moved today.", link = Story });

        var request = result.GetProperty("request");
        Assert.Equal("sent", request.GetProperty("state").GetString());
        var url = request.GetProperty("url").GetString();
        Assert.StartsWith("https://bsky.app/profile/projecteuthyna.com/post/", url);
        Assert.Equal("It is posted, at url.", result.GetProperty("next").GetString());
        var record = factory.World.BlueskyRecords.Single(r => r["text"]!.GetValue<string>() == "A made-up bill moved today.");
        Assert.Equal(Story + "?via=bsky", record["embed"]!["external"]!["uri"]!.GetValue<string>());

        var again = await Refused(client, "post", new { account = Bluesky, text = "A made-up bill moved today.", link = Story });
        Assert.Contains("went out a moment ago at " + url, again);
    }

    [Fact]
    public async Task The_same_words_go_to_each_platform_in_its_own_way()
    {
        await using var client = await Connect();

        var facebook = await Call(client, "post", new { account = "facebook:projecteuthyna", text = "A made-up vote is coming.", link = Story });
        var threads = await Call(client, "post", new { account = "threads:projecteuthyna", text = "A made-up vote is coming. #Congress", link = Story });

        Assert.Equal("sent", facebook.GetProperty("request").GetProperty("state").GetString());
        Assert.Equal("sent", threads.GetProperty("request").GetProperty("state").GetString());
        Assert.Contains(factory.World.FacebookPosts, p => p["message"] == "A made-up vote is coming." && p["link"] == Story + "?via=facebook");
        Assert.Contains(factory.World.ThreadsContainers, c =>
            c["text"] == "A made-up vote is coming." && c["topic_tag"] == "Congress" && c["link_attachment"] == Story + "?via=threads");
    }

    [Fact]
    public async Task A_second_reply_to_someone_else_waits_its_turn_and_can_be_withdrawn()
    {
        await using var client = await Connect();
        var theirs = factory.World.AddBlueskyPost("rep.example.com", "3claim", "A made-up claim.");
        var other = factory.World.AddBlueskyPost("rep.example.com", "3other", "Another made-up claim.");

        var first = (await Call(client, "post", new { account = Bluesky, text = "The roll call is in the record.", reply_to = theirs })).GetProperty("request");
        var second = await Call(client, "post", new { account = Bluesky, text = "So is this one.", reply_to = other });

        Assert.Equal("sent", first.GetProperty("state").GetString());
        var waiting = second.GetProperty("request");
        Assert.Equal("waiting", waiting.GetProperty("state").GetString());
        Assert.True(waiting.GetProperty("outreach").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, waiting.GetProperty("expected").ValueKind);
        Assert.Contains("It is waiting, not posted.", second.GetProperty("next").GetString());

        var id = waiting.GetProperty("id").GetGuid();
        var outbox = await Call(client, "our_outbox", new { });
        Assert.Contains(outbox.GetProperty("waiting").EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);

        var withdrawn = await Call(client, "withdraw", new { request = id });
        Assert.Equal("withdrawn", withdrawn.GetProperty("request").GetProperty("state").GetString());
        Assert.Contains("is withdrawn; there is nothing to withdraw", await Refused(client, "withdraw", new { request = id }));
        Assert.Contains("has already been sent", await Refused(client, "withdraw", new { request = first.GetProperty("id").GetGuid() }));
        Assert.DoesNotContain(factory.World.BlueskyRecords, r => r["text"]!.GetValue<string>() == "So is this one.");
    }

    [Fact]
    public async Task A_refused_post_says_why_and_a_failed_one_is_in_the_outbox()
    {
        await using var client = await Connect();

        var unknown = await Refused(client, "post", new { account = "mastodon:projecteuthyna", text = "Hello." });
        var tooLong = await Refused(client, "post", new { account = "threads:projecteuthyna", text = new string('a', 501) });
        var facebookReply = await Refused(client, "post", new { account = "facebook:projecteuthyna", text = "Yes.", reply_to = "https://www.facebook.com/x/posts/1" });

        Assert.Contains("is not one of our accounts. They are: bluesky:projecteuthyna.com, facebook:projecteuthyna, threads:projecteuthyna", unknown);
        Assert.Contains("Nothing was sent. The text is 501 characters and Threads takes 500.", tooLong);
        Assert.Contains("a reply isn't something the service can do on facebook yet", facebookReply);

        factory.World.OnBlueskyCreate = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"InvalidRequest","message":"A made-up refusal"}"""),
        };
        try
        {
            var failed = await Call(client, "post", new { account = Bluesky, text = "A post Bluesky will refuse." });

            Assert.Equal("failed", failed.GetProperty("request").GetProperty("state").GetString());
            Assert.Contains("A made-up refusal", failed.GetProperty("request").GetProperty("failure").GetString());
            var outbox = await Call(client, "our_outbox", new { });
            Assert.Contains(outbox.GetProperty("stopped").EnumerateArray(), r => r.GetProperty("failure").GetString()!.Contains("A made-up refusal", StringComparison.Ordinal));
            Assert.Contains("Tell the person you're working with", outbox.GetProperty("next").GetString());
        }
        finally
        {
            factory.World.OnBlueskyCreate = null;
        }
    }

    [Fact]
    public async Task Our_posts_reads_the_accounts_and_says_which_posts_the_service_made()
    {
        await using var client = await Connect();
        var made = (await Call(client, "post", new { account = Bluesky, text = "A post to find again.", link = Story })).GetProperty("request");
        var url = made.GetProperty("url").GetString()!;
        factory.World.BlueskyFeed.Add(new JsonObject
        {
            ["post"] = new JsonObject
            {
                ["uri"] = "at://did:plc:7zuwz6y53rxw5g3bm7qo4sgt/app.bsky.feed.post/" + url[(url.LastIndexOf('/') + 1)..],
                ["author"] = new JsonObject { ["did"] = "did:plc:7zuwz6y53rxw5g3bm7qo4sgt" },
                ["record"] = new JsonObject { ["text"] = "A post to find again.", ["createdAt"] = "2026-12-09T17:00:00.000Z" },
                ["likeCount"] = 3, ["replyCount"] = 0, ["repostCount"] = 1, ["quoteCount"] = 0,
            },
        });
        factory.World.FacebookFeed.Add(new JsonObject
        {
            ["id"] = "1434627783059383_77", ["created_time"] = "2026-12-08T12:00:00+0000", ["message"] = "A made-up post made by hand.",
            ["permalink_url"] = "https://www.facebook.com/projecteuthyna/posts/77",
        });

        var result = await Call(client, "our_posts", new { });

        var posts = result.GetProperty("posts").EnumerateArray().ToList();
        var ours = posts.Single(p => p.GetProperty("url").GetString() == url);
        Assert.Equal(made.GetProperty("id").GetGuid(), ours.GetProperty("request").GetGuid());
        Assert.Equal("a-made-up-story", ours.GetProperty("about").GetProperty("story").GetString());
        Assert.Equal(3, ours.GetProperty("counts").GetProperty("likes").GetInt32());
        var byHand = posts.Single(p => p.GetProperty("account").GetString() == "facebook:projecteuthyna");
        Assert.Equal(JsonValueKind.Null, byHand.GetProperty("request").ValueKind);
        Assert.Empty(result.GetProperty("unread").EnumerateArray());
    }

    [Fact]
    public async Task The_reading_role_cannot_post()
    {
        await using var client = await Connect(Read);

        var refused = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(async () =>
            await client.CallToolAsync("post", Arguments(new { account = Bluesky, text = "Not allowed." }), cancellationToken: Ct));

        Assert.Contains("requires authorization", refused.Message);
        Assert.DoesNotContain(factory.World.BlueskyRecords, r => r["text"]!.GetValue<string>() == "Not allowed.");
    }
}
