using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Social.Members;
using Xunit;

namespace Social.Tests;

/// <summary>The member account tools as an agent sees them, over a stand-in for the site's API.</summary>
public sealed class MemberSocialsToolsTests : IClassFixture<McpEndpointTests.Factory>
{
    private const string Write = "Social.Members.Write";
    private const string Both = $"Social.Read,{Write}";
    private const string AdaBluesky = "https://bsky.app/profile/madeup.example.test";

    private readonly McpEndpointTests.Factory _factory;
    private FakeMemberSocialsApi Api => _factory.Members;

    public MemberSocialsToolsTests(McpEndpointTests.Factory factory)
    {
        _factory = factory;
        Api.Held.Clear();
        Api.Reads.Clear();
        Api.PageSize = 100;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<McpClient> Connect(string roles = Both)
    {
        var http = _factory.CreateClient();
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

    private static object Account(
        string member, string address, string kind = "official", bool canShow = true, string? note = null, string jurisdiction = "us") =>
        note is null
            ? new { jurisdiction, member, address, kind, canShow }
            : new { jurisdiction, member, address, kind, canShow, note };

    [Fact]
    public async Task The_members_role_alone_shows_the_three_tools_that_change_the_list()
    {
        await using var client = await Connect(Write);

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(
            ["add_member_social", "remove_member_social", "update_member_social"], tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.NotNull(t.ProtocolTool.OutputSchema));
        Assert.All(tools, t => Assert.NotEqual(true, t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public async Task The_reading_role_reads_the_list_and_cannot_change_it()
    {
        await using var client = await Connect("Social.Read");

        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: Ct), t => t.Name.Contains("member_social"));
        Assert.Equal("member_socials", tool.Name);
        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        try
        {
            var result = await client.CallToolAsync(
                "add_member_social",
                new Dictionary<string, object?> { ["accounts"] = JsonSerializer.SerializeToNode(new[] { Account("A000001", AdaBluesky) }) },
                cancellationToken: Ct);
            Assert.True(result.IsError, "The call went through.");
        }
        catch (ModelContextProtocol.McpException)
        {
        }
        Assert.Empty(Api.Held);
    }

    [Fact]
    public async Task An_account_names_its_kind_from_the_three_and_must_say_whether_it_can_be_shown()
    {
        await using var client = await Connect();
        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        var account = tools.Single(t => t.Name == "add_member_social").JsonSchema
            .GetProperty("properties").GetProperty("accounts").GetProperty("items");

        Assert.Equal(
            ["address", "canShow", "jurisdiction", "kind", "member"],
            account.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order());
        Assert.Contains("official", account.GetProperty("properties").GetProperty("kind").GetRawText());
        Assert.Contains("personal", account.GetProperty("properties").GetProperty("kind").GetRawText());
    }

    [Fact]
    public async Task A_member_can_hold_several_accounts_of_one_kind_on_one_platform()
    {
        await using var client = await Connect();

        var added = await Call(client, "add_member_social", new
        {
            accounts = new[]
            {
                Account("A000001", "https://x.com/SenMadeup"),
                Account("A000001", "https://x.com/MadeupPress"),
                Account("A000001", "https://x.com/AdaMadeup", kind: "personal", canShow: false, note: "Linked from her campaign site."),
            },
        });

        Assert.Equal(3, added.GetProperty("done").GetInt32());
        Assert.Equal(0, added.GetProperty("refused").GetInt32());
        Assert.All(added.GetProperty("results").EnumerateArray(), r => Assert.Equal("added", r.GetProperty("status").GetString()));

        var read = await Call(client, "member_socials", new { jurisdiction = "us", members = new[] { "A000001" } });
        var member = Assert.Single(read.GetProperty("members").EnumerateArray());
        Assert.Equal("Ada Madeup", member.GetProperty("name").GetString());
        Assert.Equal(3, member.GetProperty("accounts").GetArrayLength());
        var personal = member.GetProperty("accounts")[2];
        Assert.Equal("x", personal.GetProperty("platform").GetString());
        Assert.Equal("AdaMadeup", personal.GetProperty("handle").GetString());
        Assert.False(personal.GetProperty("canShow").GetBoolean());
        Assert.Equal("Linked from her campaign site.", personal.GetProperty("note").GetString());
    }

    [Fact]
    public async Task One_bad_account_doesnt_stop_the_rest_and_says_what_to_do()
    {
        await using var client = await Connect();

        var added = await Call(client, "add_member_social", new
        {
            accounts = new[]
            {
                Account("A000001", AdaBluesky),
                Account("Z999999", "https://x.com/Nobody"),
                Account("B000002", "https://x.com/RepInvented", kind: "campaign"),
                Account("101", "https://x.com/DeePretend", jurisdiction: "zz"),
            },
        });

        Assert.Equal(2, added.GetProperty("done").GetInt32());
        Assert.Equal(2, added.GetProperty("refused").GetInt32());
        var results = added.GetProperty("results");
        Assert.Equal(["added", "refused", "added", "refused"], results.EnumerateArray().Select(r => r.GetProperty("status").GetString()));
        Assert.Equal([1, 2, 3, 4], results.EnumerateArray().Select(r => r.GetProperty("item").GetInt32()));
        Assert.Equal(
            "There is no such member. member_socials with the member's name gives their id. [code: member_not_found]",
            results[1].GetProperty("why").GetString());
        Assert.EndsWith("[code: jurisdiction_unknown]", results[3].GetProperty("why").GetString());
        Assert.Contains("send only those again", added.GetProperty("next").GetString());
        Assert.Equal(2, Api.Held.Count);
    }

    [Fact]
    public async Task Adding_an_account_already_held_changes_nothing_and_says_what_wasnt_applied()
    {
        var held = Api.Hold("us", "A000001", AdaBluesky, kind: "official", canShow: false, note: "From her Senate page.");
        await using var client = await Connect();

        var again = await Call(client, "add_member_social", new
        {
            accounts = new[] { Account("A000001", AdaBluesky, kind: "campaign", canShow: true, note: "A new note.") },
        });

        var result = Assert.Single(again.GetProperty("results").EnumerateArray());
        Assert.Equal("held", result.GetProperty("status").GetString());
        Assert.Equal(held.Id, result.GetProperty("account").GetProperty("id").GetString());
        var why = result.GetProperty("why").GetString();
        Assert.Contains("its kind is official", why);
        Assert.Contains("its canShow is false", why);
        Assert.Contains("its note is the one it had", why);
        Assert.Contains("update_member_social changes it", why);
        Assert.Equal(1, again.GetProperty("done").GetInt32());
        Assert.Equal(held, Assert.Single(Api.Held).Account);
    }

    [Fact]
    public async Task A_change_touches_only_what_it_gives_and_an_empty_note_removes_the_note()
    {
        var first = Api.Hold("us", "A000001", AdaBluesky, note: "From her Senate page.");
        var second = Api.Hold("us", "B000002", "https://x.com/RepInvented", kind: "campaign");
        await using var client = await Connect();

        var changed = await Call(client, "update_member_social", new
        {
            changes = new object[]
            {
                new { account = first.Id, canShow = false, note = "" },
                new { account = second.Id, kind = "personal", note = "His own, by his campaign site." },
                new { account = "acct-nope", canShow = false },
            },
        });

        Assert.Equal(
            ["changed", "changed", "refused"],
            changed.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("status").GetString()));
        Assert.Contains("[code: account_not_found]", changed.GetProperty("results")[2].GetProperty("why").GetString());
        Assert.Equal("Ben Invented", changed.GetProperty("results")[1].GetProperty("member").GetProperty("name").GetString());
        var ada = Api.Held.Single(h => h.Account.Id == first.Id).Account;
        Assert.Equal((false, null, "official", AdaBluesky), (ada.CanShow, ada.Note, ada.Kind, ada.Address));
        var ben = Api.Held.Single(h => h.Account.Id == second.Id).Account;
        Assert.Equal((true, "His own, by his campaign site.", "personal"), (ben.CanShow, ben.Note, ben.Kind));
    }

    [Fact]
    public async Task A_change_that_gives_nothing_stops_the_call_before_anything_is_sent()
    {
        var held = Api.Hold("us", "A000001", AdaBluesky);
        await using var client = await Connect();

        var said = await Refused(client, "update_member_social", new
        {
            changes = new object[] { new { account = held.Id, canShow = false }, new { account = held.Id } },
        });

        Assert.Contains("Change 2 gives nothing to change", said);
        Assert.True(Assert.Single(Api.Held).Account.CanShow);
    }

    [Fact]
    public async Task Removing_deletes_the_accounts_named_and_reports_each()
    {
        var gone = Api.Hold("us", "A000001", "https://x.com/Mistyped");
        var kept = Api.Hold("us", "A000001", AdaBluesky);
        await using var client = await Connect();

        var removed = await Call(client, "remove_member_social", new { accounts = new[] { gone.Id, gone.Id } });

        Assert.Equal(
            ["removed", "refused"],
            removed.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("status").GetString()));
        Assert.Equal("https://x.com/Mistyped", removed.GetProperty("results")[0].GetProperty("account").GetProperty("address").GetString());
        Assert.Equal(kept, Assert.Single(Api.Held).Account);
    }

    [Fact]
    public async Task More_than_a_hundred_or_none_is_refused_before_anything_is_sent()
    {
        await using var client = await Connect();

        var many = await Refused(client, "add_member_social", new
        {
            accounts = Enumerable.Range(0, 101).Select(n => Account("A000001", $"https://x.com/Made{n}")).ToArray(),
        });
        var none = await Refused(client, "remove_member_social", new { accounts = Array.Empty<string>() });

        Assert.Contains("takes up to 100 at a time and 101 were given", many);
        Assert.Contains("accounts is empty", none);
        Assert.Empty(Api.Held);
    }

    [Fact]
    public async Task A_jurisdiction_read_can_be_narrowed_and_comes_in_pages()
    {
        Api.Hold("us", "A000001", AdaBluesky);
        Api.Hold("us", "A000001", "https://x.com/SenMadeup", canShow: false);
        Api.Hold("us", "B000002", "https://bsky.app/profile/invented.example.test", kind: "campaign");
        Api.Hold("wa", "101", "https://bsky.app/profile/pretend.example.test");
        Api.PageSize = 1;
        await using var client = await Connect("Social.Read");

        var first = await Call(client, "member_socials", new { jurisdiction = "US", platform = "Bluesky" });

        Assert.Equal(2, first.GetProperty("sitting").GetInt32());
        Assert.Equal(2, first.GetProperty("total").GetInt32());
        var ada = Assert.Single(first.GetProperty("members").EnumerateArray());
        Assert.Equal("A000001", ada.GetProperty("memberId").GetString());
        Assert.Equal(AdaBluesky, Assert.Single(ada.GetProperty("accounts").EnumerateArray()).GetProperty("address").GetString());
        Assert.Contains("cursor", first.GetProperty("next").GetString());

        var second = await Call(client, "member_socials", new
        {
            jurisdiction = "us", platform = "bluesky", cursor = first.GetProperty("cursor").GetString(),
        });
        Assert.Equal("B000002", Assert.Single(second.GetProperty("members").EnumerateArray()).GetProperty("memberId").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("cursor").ValueKind);

        var shown = await Call(client, "member_socials", new { jurisdiction = "us", kind = "official", canShow = false });
        Assert.Equal("https://x.com/SenMadeup",
            Assert.Single(Assert.Single(shown.GetProperty("members").EnumerateArray()).GetProperty("accounts").EnumerateArray())
                .GetProperty("address").GetString());
        Assert.Equal(new MemberSocialsQuery("us", Kind: "official", CanShow: false), Api.Reads[^1]);
    }

    [Fact]
    public async Task A_member_found_by_name_comes_back_even_with_nothing_held()
    {
        await using var client = await Connect("Social.Read");

        var read = await Call(client, "member_socials", new { name = "pretend" });

        var member = Assert.Single(read.GetProperty("members").EnumerateArray());
        Assert.Equal(("wa", "101"), (member.GetProperty("code").GetString(), member.GetProperty("memberId").GetString()));
        Assert.Equal(0, member.GetProperty("accounts").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("sitting").ValueKind);
    }

    [Fact]
    public async Task An_address_finds_whose_account_it_is()
    {
        Api.Hold("us", "B000002", "https://x.com/RepInvented");
        await using var client = await Connect("Social.Read");

        var whose = await Call(client, "member_socials", new { address = "https://x.com/RepInvented" });
        var nobody = await Call(client, "member_socials", new { address = "https://x.com/Stranger" });

        Assert.Equal("Ben Invented", Assert.Single(whose.GetProperty("members").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(0, nobody.GetProperty("members").GetArrayLength());
        Assert.Equal("The account isn't held for any member.", nobody.GetProperty("next").GetString());
    }

    [Fact]
    public async Task Missing_lists_the_sitting_members_with_no_account_that_fits()
    {
        Api.Hold("us", "A000001", "https://x.com/SenMadeup");
        await using var client = await Connect("Social.Read");

        var nothing = await Call(client, "member_socials", new { jurisdiction = "us", missing = true });
        var noBluesky = await Call(client, "member_socials", new { jurisdiction = "us", platform = "bluesky", missing = true });

        // Cy Former has left office, so he is never missing.
        var ben = Assert.Single(nothing.GetProperty("members").EnumerateArray());
        Assert.Equal("B000002", ben.GetProperty("memberId").GetString());
        Assert.Equal("https://example.test/B000002", ben.GetProperty("website").GetString());
        Assert.Equal((2, 1), (nothing.GetProperty("sitting").GetInt32(), nothing.GetProperty("total").GetInt32()));
        Assert.Equal(
            ["A000001", "B000002"],
            noBluesky.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("memberId").GetString()));
    }

    [Fact]
    public async Task Missing_with_no_jurisdiction_covers_everyone_and_a_limit_sets_the_page()
    {
        await using var client = await Connect("Social.Read");

        var everyone = await Call(client, "member_socials", new { missing = true, limit = 2 });

        Assert.Equal(3, everyone.GetProperty("total").GetInt32());
        Assert.Equal(2, everyone.GetProperty("members").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, everyone.GetProperty("sitting").ValueKind);
        Assert.Equal(new MemberSocialsQuery(Missing: true, Limit: 2), Api.Reads[^1]);
    }

    [Fact]
    public async Task A_change_to_an_address_the_member_already_holds_is_refused_with_what_to_do()
    {
        Api.Hold("us", "A000001", AdaBluesky);
        var other = Api.Hold("us", "A000001", "https://x.com/SenMadeup");
        await using var client = await Connect();

        var changed = await Call(client, "update_member_social", new { changes = new[] { new { account = other.Id, address = AdaBluesky } } });

        var why = Assert.Single(changed.GetProperty("results").EnumerateArray()).GetProperty("why").GetString();
        Assert.StartsWith("The member already has that account. The member already holds an account at that address", why);
        Assert.EndsWith("[code: already_held]", why);
    }

    [Fact]
    public async Task The_read_says_what_it_needs()
    {
        await using var client = await Connect("Social.Read");

        Assert.Contains("Say which members", await Refused(client, "member_socials", new { platform = "bluesky" }));
        Assert.Contains("members needs the jurisdiction", await Refused(client, "member_socials", new { members = new[] { "A000001" } }));
        Assert.Contains("missing reads a whole jurisdiction", await Refused(client, "member_socials", new { name = "Ada", missing = true }));
        Assert.Contains("limit must be from 1 to 200", await Refused(client, "member_socials", new { jurisdiction = "us", limit = 500 }));
        Assert.Empty(Api.Reads);
    }

    [Fact]
    public async Task Failures_of_the_API_are_said_in_words_an_agent_can_act_on()
    {
        await using var client = await Connect();
        var one = new { accounts = new[] { Account("A000001", AdaBluesky) } };

        Api.FailNext = new MemberSocialsAccessException(HttpStatusCode.Forbidden);
        Assert.Contains("didn't accept the social service's identity", await Refused(client, "add_member_social", one));

        Api.FailNext = new MemberSocialsNotThereException();
        Assert.Contains("doesn't have the calls for members' accounts", await Refused(client, "member_socials", new { jurisdiction = "us" }));

        Api.FailNext = new HttpRequestException("The API answered 503.");
        Assert.Contains("what was done can't be told", await Refused(client, "add_member_social", one));

        Api.FailNext = new MemberSocialsProblem(new JsonObject
        {
            ["code"] = "invalid_request", ["title"] = "The request is not valid.", ["field"] = "accounts[0].address",
        });
        Assert.Equal(
            "The request is not valid. The field at fault is accounts[0].address. [code: invalid_request] Nothing was changed.",
            (await Refused(client, "add_member_social", one)).Split(": ", 2)[^1]);

        Api.AnswerShort = true;
        Assert.Contains("answered for 0 items and 1 were sent", await Refused(client, "add_member_social", one));
    }
}
