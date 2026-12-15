using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Social.Images;
using Social.Record;
using Xunit;

namespace Social.Tests;

/// <summary>
/// The MCP endpoint as a client sees it. Entra's tokens are stood in for by a
/// test scheme that takes the caller's roles from a header.
/// </summary>
public sealed class McpEndpointTests(McpEndpointTests.Factory factory) : IClassFixture<McpEndpointTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeRecordApi Api { get; } = new();
        public FakeShareImagesApi Images { get; } = new();
        public FakeMemberSocialsApi Members { get; } = new();
        public FakeWorld World { get; } = new();
        public FakeSecrets Secrets { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("VERSION", "test-sha");
            // Requests are kept in memory, and the platforms and the vault are stand-ins.
            builder.UseSetting("Posting:Database:Host", "");
            builder.UseSetting("Listening:Enabled", "false");
            builder.UseSetting("Posting:Accounts:bluesky:Secret", "bluesky-secret");
            builder.UseSetting("Posting:Accounts:facebook:Secret", "facebook-secret");
            builder.UseSetting("Posting:Accounts:threads:Secret", "threads-secret");
            Secrets.Secrets["bluesky-secret"] = new("made-up-app-password", DateTimeOffset.UtcNow);
            Secrets.Secrets["facebook-secret"] = new("made-up-system-user-token", DateTimeOffset.UtcNow);
            Secrets.Secrets["threads-secret"] = new("made-up-threads-token", DateTimeOffset.UtcNow);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<Social.Posting.ISecretStore>(Secrets);
                foreach (var client in new[]
                {
                    Social.Posting.LinkCards.HttpClient, Social.Posting.Platforms.Bluesky.HttpClient,
                    Social.Posting.Platforms.Facebook.HttpClient, Social.Posting.Platforms.Threads.HttpClient,
                })
                {
                    services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => World);
                }
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, HeaderRoles>(HeaderRoles.Name, null);
                services.Configure<AuthenticationOptions>(o => o.DefaultScheme = HeaderRoles.Name);
                services.AddSingleton<IRecordApi>(Api);
                services.AddSingleton<IShareImagesApi>(Images);
                services.AddSingleton<Social.Members.IMemberSocialsApi>(Members);
                services.Configure<ImagesOptions>(o => o.PollInterval = TimeSpan.Zero);
                // The API's guidance document isn't there, so the build's copy describes the image tools.
                services.AddHttpClient(ImageGuidance.HttpClient)
                    .ConfigurePrimaryHttpMessageHandler(() => new NotThere());
                services.AddSingleton<TimeProvider>(new FixedTime(new DateTimeOffset(2026, 12, 9, 17, 0, 0, TimeSpan.Zero)));
            });
        }
    }

    private sealed class NotThere : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>Authenticates a request that carries X-Test-Roles, with those roles.</summary>
    private sealed class HeaderRoles(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Roles", out var roles))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            var identity = new ClaimsIdentity(
                roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("roles", r)),
                Name, "name", "roles");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    private HttpRequestMessage Post(string body, string? roles)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (roles is not null)
        {
            request.Headers.Add("X-Test-Roles", roles);
        }
        return request;
    }

    private async Task<McpClient> Connect(string roles)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    [Fact]
    public async Task Without_a_token_the_caller_is_pointed_to_sign_in()
    {
        var client = factory.CreateClient();

        var response = await client.SendAsync(Post(ListTools, roles: null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter);

        using var metadata = JsonDocument.Parse(
            await client.GetStringAsync("/.well-known/oauth-protected-resource/mcp", Ct));
        var root = metadata.RootElement;
        Assert.Equal("http://localhost/mcp", root.GetProperty("resource").GetString());
        Assert.Equal("Euthyna Social", root.GetProperty("resource_name").GetString());
        Assert.Equal("http://localhost", Assert.Single(root.GetProperty("authorization_servers").EnumerateArray()).GetString());
        Assert.Equal(
            "api://636c4e39-a881-447f-aff0-4f17b887913c/access_as_user",
            root.GetProperty("scopes_supported")[0].GetString());
    }

    [Fact]
    public async Task Introduces_itself_as_Euthyna_Social()
    {
        await using var client = await Connect("Social.Read");

        var info = client.ServerInfo;
        Assert.NotNull(info);
        Assert.Equal("euthyna-social", info.Name);
        Assert.Equal("Euthyna Social", info.Title);
        Assert.Equal("test-sha", info.Version);
        Assert.Equal("https://projecteuthyna.com/", info.WebsiteUrl);
        Assert.Contains("create_work_item", client.ServerInstructions);
    }

    [Fact]
    public async Task Clients_on_the_older_handshake_get_the_same_introduction()
    {
        var response = await factory.CreateClient().SendAsync(Post("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18",
             "capabilities":{},"clientInfo":{"name":"some-client","version":"1"}}}
            """, roles: "Social.Read"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').Single(line => line.StartsWith("data:"))["data:".Length..];
        using var message = JsonDocument.Parse(json);
        var result = message.RootElement.GetProperty("result");
        Assert.Equal("Euthyna Social", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.Contains("create_work_item", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task A_caller_without_a_role_is_refused()
    {
        var response = await factory.CreateClient().SendAsync(Post(ListTools, roles: "Something.Else"), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Health_and_root_stay_open()
    {
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/", Ct)).StatusCode);
    }

    [Fact]
    public async Task Lists_bills_that_moved_as_a_read_only_tool()
    {
        await using var client = await Connect("Social.Read");

        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: Ct), t => t.Name == "bills_that_moved");

        Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        var properties = tool.JsonSchema.GetProperty("properties");
        Assert.Equal(
            ["days", "limit", "with_text_only"],
            properties.EnumerateObject().Select(p => p.Name).Order());
        Assert.False(tool.JsonSchema.TryGetProperty("required", out var required) && required.GetArrayLength() > 0);
        Assert.NotNull(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public async Task Returns_the_bills_as_structured_content()
    {
        factory.Api.AddBill("hr-119-9001", "on_floor_origin", new DateOnly(2026, 12, 8), "Placed on the Union Calendar.");
        await using var client = await Connect("Social.Read");

        var result = await client.CallToolAsync("bills_that_moved", new Dictionary<string, object?> { ["days"] = 3 }, cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        var content = result.StructuredContent!.Value;
        Assert.Equal("2026-12-07", content.GetProperty("window").GetProperty("from").GetString());
        Assert.False(content.GetProperty("truncated").GetBoolean());
        var bill = content.GetProperty("bills")[0];
        Assert.Equal("us", bill.GetProperty("bill").GetProperty("jurisdiction").GetString());
        Assert.Equal("hr-119-9001", bill.GetProperty("bill").GetProperty("ref").GetString());
        Assert.Equal("On the floor", bill.GetProperty("stage").GetProperty("label").GetString());
        Assert.False(bill.GetProperty("stageMayBeBehind").GetBoolean());
        Assert.True(bill.GetProperty("text").GetProperty("inRecord").GetBoolean());
    }

    [Fact]
    public async Task Says_what_was_wrong_with_the_arguments()
    {
        await using var client = await Connect("Social.Read");

        var result = await client.CallToolAsync("bills_that_moved", new Dictionary<string, object?> { ["days"] = 90 }, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.EndsWith("days must be from 1 to 31.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }
}
