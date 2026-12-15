using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Social.Tests;

/// <summary>The image tools as an agent sees them, over a stand-in for the site's API.</summary>
public sealed class ImageToolsTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    private const string Write = "Social.Images.Write";
    private static readonly string[] ImageTools =
        ["get_image", "get_story_card", "make_image", "redraw_image", "revise_image", "set_story_card"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<McpClient> Connect(string roles = Write)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static async Task<JsonElement> Call(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(
            tool, JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object?)a.Value),
            cancellationToken: Ct);
        Assert.False(result.IsError == true, Text(result));
        return result.StructuredContent!.Value;
    }

    private static async Task<string> Refused(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(
            tool, JsonSerializer.SerializeToNode(arguments)!.AsObject().ToDictionary(a => a.Key, a => (object?)a.Value),
            cancellationToken: Ct);
        Assert.True(result.IsError);
        return Text(result);
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static readonly object Words = new
    {
        about = new { jurisdiction = "us", bill = "hr-119-9001" },
        headline = "A made-up\nheadline.",
        note = "Out of a made-up committee.",
        alt = "The words: A made-up headline.",
    };

    [Fact]
    public async Task The_image_role_alone_shows_the_image_tools_and_no_others()
    {
        await using var client = await Connect(Write);

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(ImageTools, tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.NotNull(t.ProtocolTool.OutputSchema));
        Assert.Equal(
            ["get_image", "get_story_card"],
            tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true).Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Both_roles_show_everything()
    {
        await using var client = await Connect($"Social.Read,{Write}");

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(
            new[] { "bills_that_moved", "check_post", "feed_status", "follow_list", "member_socials", "our_accounts", "our_outbox", "our_posts", "scored_posts" }.Concat(ImageTools).Order(StringComparer.Ordinal),
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_reading_role_cannot_make_an_image()
    {
        await using var client = await Connect("Social.Read");

        var before = factory.Images.Images.Count;

        // The server answers with an error result or a protocol error; either way nothing is made.
        try
        {
            var result = await client.CallToolAsync(
                "make_image", new Dictionary<string, object?> { ["headline"] = "A headline.", ["alt"] = "Alt." },
                cancellationToken: Ct);
            Assert.True(result.IsError, "The call went through.");
        }
        catch (ModelContextProtocol.McpException)
        {
        }
        Assert.Equal(before, factory.Images.Images.Count);
    }

    [Fact]
    public async Task The_arguments_carry_the_APIs_guidance_and_then_the_tools_own_words()
    {
        await using var client = await Connect();
        var tools = await client.ListToolsAsync(cancellationToken: Ct);
        string Described(string tool, params string[] path) => path
            .Aggregate(tools.Single(t => t.Name == tool).JsonSchema, (node, name) => node.GetProperty("properties").GetProperty(name))
            .GetProperty("description").GetString()!;

        Assert.StartsWith("Stops the scroll.", Described("make_image", "headline"));
        Assert.StartsWith("What to draw, in a sentence", Described("make_image", "picture"));
        Assert.EndsWith("Leave out for an image of words only.", Described("make_image", "picture"));
        Assert.StartsWith("The bill's id in the record", Described("make_image", "about", "bill"));

        var deck = Described("revise_image", "deck");
        Assert.StartsWith("Says what the bill does", deck);
        Assert.EndsWith("Leave out to keep the deck.", deck);
        Assert.DoesNotContain("Null removes", deck);
        var revise = tools.Single(t => t.Name == "revise_image").JsonSchema;
        Assert.Equal(["image"], revise.GetProperty("required").EnumerateArray().Select(r => r.GetString()));

        // What is required can't be null, and remove takes only the parts that can go.
        var about = revise.GetProperty("properties").GetProperty("about");
        Assert.Equal(["jurisdiction"], about.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("string", about.GetProperty("properties").GetProperty("jurisdiction").GetProperty("type").GetString());
        var parts = revise.GetProperty("properties").GetProperty("remove").GetProperty("items");
        Assert.Equal(["deck", "note", "picture"], parts.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("string", parts.GetProperty("type").GetString());
    }

    [Fact]
    public async Task An_image_of_words_comes_back_ready_with_its_preview()
    {
        await using var client = await Connect();

        var result = await Call(client, "make_image", Words);

        var image = result.GetProperty("image");
        Assert.Equal("ready", image.GetProperty("status").GetString());
        Assert.Equal("A made-up\nheadline.", image.GetProperty("headline").GetString());
        Assert.Equal("Bill · H.R. 9001 · December 8, 2026", image.GetProperty("eyebrow").GetString());
        Assert.Equal("hr-119-9001", image.GetProperty("about").GetProperty("bill").GetString());
        Assert.EndsWith(image.GetProperty("version").GetString()!, image.GetProperty("previewUrl").GetString());
        Assert.Equal(1200, image.GetProperty("stored").GetProperty("width").GetInt32());
        Assert.Contains("alt text beside it", result.GetProperty("next").GetString());
    }

    [Fact]
    public async Task An_illustrated_image_is_drawing_until_get_image_finds_it_ready()
    {
        await using var client = await Connect();

        var made = await Call(client, "make_image", new
        {
            headline = "A made-up headline.", alt = "A drawing of a made-up thing.", picture = "A made-up thing on a table.",
        });

        Assert.Equal("drawing", made.GetProperty("image").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, made.GetProperty("image").GetProperty("previewUrl").ValueKind);
        Assert.Contains("get_image", made.GetProperty("next").GetString());

        var read = await Call(client, "get_image", new { image = made.GetProperty("image").GetProperty("image").GetGuid() });

        Assert.Equal("ready", read.GetProperty("image").GetProperty("status").GetString());
        Assert.NotNull(read.GetProperty("image").GetProperty("picture").GetProperty("id").GetString());
        Assert.NotNull(read.GetProperty("image").GetProperty("previewUrl").GetString());
    }

    [Fact]
    public async Task Revising_sends_only_what_was_given()
    {
        await using var client = await Connect();
        var id = (await Call(client, "make_image", Words)).GetProperty("image").GetProperty("image").GetGuid();

        var revised = await Call(client, "revise_image", new
        {
            image = id, headline = "A shorter one.", deck = "", note = (string?)null, remove = new[] { "note" },
        });

        var changes = factory.Images.Revisions.Single(r => r.Image == id).Changes;
        Assert.Equal(["headline", "note"], changes.Select(c => c.Key).Order());
        Assert.Null(changes["note"]);
        Assert.Equal("A shorter one.", revised.GetProperty("image").GetProperty("headline").GetString());
        Assert.Equal(JsonValueKind.Null, revised.GetProperty("image").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task Revising_refuses_a_call_that_changes_nothing_or_contradicts_itself()
    {
        await using var client = await Connect();
        var id = (await Call(client, "make_image", Words)).GetProperty("image").GetProperty("image").GetGuid();
        var before = factory.Images.Revisions.Count;

        Assert.Contains("Nothing to change", await Refused(client, "revise_image", new { image = id }));
        Assert.Contains("both given and in remove", await Refused(client, "revise_image", new
        {
            image = id, deck = "A deck.", remove = new[] { "deck" },
        }));
        await Refused(client, "revise_image", new { image = id, remove = new[] { "headline" } });
        Assert.Equal(before, factory.Images.Revisions.Count);
    }

    [Fact]
    public async Task A_redraw_names_the_picture_it_replaces()
    {
        await using var client = await Connect();
        var made = await Call(client, "make_image", new
        {
            headline = "A made-up headline.", alt = "A drawing.", picture = "A made-up thing on a table.",
        });
        var id = made.GetProperty("image").GetProperty("image").GetGuid();
        var picture = (await Call(client, "get_image", new { image = id }))
            .GetProperty("image").GetProperty("picture").GetProperty("id").GetString();

        var redrawn = await Call(client, "redraw_image", new { image = id, replaces = picture });

        Assert.Equal((id, picture), factory.Images.Redraws.Last());
        Assert.Equal("drawing", redrawn.GetProperty("image").GetProperty("status").GetString());

        var current = (await Call(client, "get_image", new { image = id }))
            .GetProperty("image").GetProperty("picture").GetProperty("id").GetString();
        var repeated = await Call(client, "redraw_image", new { image = id, replaces = picture });

        Assert.Equal("ready", repeated.GetProperty("image").GetProperty("status").GetString());
        Assert.Contains($"Nothing was drawn: replaces didn't name the image's current picture, which is {current}",
            repeated.GetProperty("next").GetString());
    }

    [Fact]
    public async Task A_refusal_says_what_happened_what_to_do_and_the_code()
    {
        await using var client = await Connect();

        factory.Images.RefuseNext = FakeShareImagesApi.Problem(
            422, "headline_too_long", "The headline does not fit.", ("linesAllowed", 3), ("linesNeeded", 5));
        var tooLong = await Refused(client, "make_image", Words);

        Assert.EndsWith(
            "The headline does not fit. It needs 5 lines and 3 fit. Shorten it. " +
            "[code: headline_too_long, linesAllowed: 3, linesNeeded: 5]", tooLong);

        factory.Images.RefuseNext = FakeShareImagesApi.Problem(
            429, "daily_drawing_cap", "Today's drawings are used up.", ("cap", 12), ("resetsAt", "2026-12-11T00:00:00Z"));
        var capped = await Refused(client, "make_image", Words);

        Assert.Contains("Make the image without a picture, or wait.", capped);
        Assert.Contains("after 2026-12-11T00:00:00Z", capped);

        factory.Images.RefuseNext = FakeShareImagesApi.Problem(418, "something_new", "A refusal this service hasn't met.");
        Assert.EndsWith("A refusal this service hasn't met. [code: something_new]", await Refused(client, "make_image", Words));
    }

    [Fact]
    public async Task A_card_set_before_the_story_is_published_waits_and_says_how_to_check()
    {
        await using var client = await Connect();
        var image = (await Call(client, "make_image", Words)).GetProperty("image");
        var id = image.GetProperty("image").GetGuid();

        var set = await Call(client, "set_story_card", new
        {
            story = " made-up-story-1 ", image = id, version = image.GetProperty("version").GetString(),
        });

        Assert.False(set.GetProperty("published").GetBoolean());
        Assert.Equal("The words: A made-up headline.", set.GetProperty("shareImage").GetProperty("alt").GetString());
        Assert.Contains("get_story_card", set.GetProperty("next").GetString());

        var card = await Call(client, "get_story_card", new { story = "made-up-story-1" });

        Assert.Equal(id, card.GetProperty("image").GetGuid());
        Assert.False(card.GetProperty("carried").GetBoolean());
        Assert.Equal("not_published", card.GetProperty("notCarriedBecause").GetString());
    }

    [Fact]
    public async Task A_card_cannot_be_set_from_a_version_that_has_been_revised()
    {
        await using var client = await Connect();
        var image = (await Call(client, "make_image", Words)).GetProperty("image");
        var id = image.GetProperty("image").GetGuid();
        var revised = await Call(client, "revise_image", new { image = id, headline = "Another." });

        var refused = await Refused(client, "set_story_card", new
        {
            story = "made-up-story-2", image = id, version = image.GetProperty("version").GetString(),
        });

        Assert.Contains($"its version is now {revised.GetProperty("image").GetProperty("version").GetString()}", refused);
        Assert.Contains("[code: version_not_current", refused);
        Assert.False(factory.Images.Cards.ContainsKey("made-up-story-2"));
    }
}
