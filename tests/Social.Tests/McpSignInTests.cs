using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Social.Mcp;
using Xunit;

namespace Social.Tests;

/// <summary>
/// The sign-in endpoints in front of Entra, as an MCP client walks them:
/// discovery, registration, the redirect to Entra, and the token exchange.
/// Entra's token endpoint is stood in for by a handler that records what it was sent.
/// </summary>
public sealed class McpSignInTests(McpSignInTests.Factory factory) : IClassFixture<McpSignInTests.Factory>
{
    private const string Tenant = "396b8025-479d-428b-9ff5-19ab1b5d7648";
    private const string PublicClient = "0b188d53-6c89-4e94-b073-9e15b72156de";
    private const string Scope = "api://636c4e39-a881-447f-aff0-4f17b887913c/access_as_user";

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeEntra Entra { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
            => builder.UseSetting("Listening:Enabled", "false").ConfigureTestServices(services =>
                services.AddHttpClient(McpSignIn.EntraClient).ConfigurePrimaryHttpMessageHandler(() => Entra));
    }

    public sealed class FakeEntra : HttpMessageHandler
    {
        public Uri? Url { get; private set; }
        public Dictionary<string, string> Form { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri;
            Form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct))
                .ToDictionary(f => f.Key, f => f.Value.ToString());
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Names_its_own_endpoints_for_discovery()
    {
        using var metadata = JsonDocument.Parse(await Client().GetStringAsync("/.well-known/oauth-authorization-server", Ct));
        var root = metadata.RootElement;

        Assert.Equal("http://localhost", root.GetProperty("issuer").GetString());
        Assert.Equal("http://localhost/authorize", root.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("http://localhost/token", root.GetProperty("token_endpoint").GetString());
        Assert.Equal("http://localhost/register", root.GetProperty("registration_endpoint").GetString());
        Assert.Equal(["S256"], root.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["none"], root.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(Scope, root.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Every_client_registers_as_the_public_client()
    {
        var response = await Client().PostAsync("/register",
            new StringContent("""{"client_name":"Claude","redirect_uris":["https://claude.ai/api/mcp/auth_callback"]}"""), Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var registration = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = registration.RootElement;
        Assert.Equal(PublicClient, root.GetProperty("client_id").GetString());
        Assert.Equal("none", root.GetProperty("token_endpoint_auth_method").GetString());
        Assert.False(root.TryGetProperty("client_secret", out _));
        Assert.Contains("https://global.consent.azure-apim.net/redirect",
            root.GetProperty("redirect_uris").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Authorize_sends_the_client_to_Entra_for_this_servers_scope()
    {
        var response = await Client().GetAsync(
            "/authorize?response_type=code&client_id=" + PublicClient +
            "&redirect_uri=https%3A%2F%2Fclaude.ai%2Fapi%2Fmcp%2Fauth_callback&state=abc%2B1" +
            "&code_challenge=xyz&code_challenge_method=S256&scope=whatever" +
            "&resource=http%3A%2F%2Flocalhost%2Fmcp", Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize", location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(PublicClient, query["client_id"]);
        Assert.Equal("https://claude.ai/api/mcp/auth_callback", query["redirect_uri"]);
        Assert.Equal("abc+1", query["state"]);
        Assert.Equal("xyz", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal($"{Scope} openid offline_access", query["scope"]);
        Assert.False(query.ContainsKey("resource"));
    }

    [Fact]
    public async Task Token_goes_to_Entra_without_the_resource_parameter()
    {
        var response = await Client().PostAsync("/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = "the-code",
            ["code_verifier"] = "the-verifier",
            ["redirect_uri"] = "https://claude.ai/api/mcp/auth_callback",
            ["client_id"] = PublicClient,
            ["resource"] = "http://localhost/mcp",
        }), Ct);

        // Entra's answer comes back as it was.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("""{"error":"invalid_grant"}""", await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token", factory.Entra.Url!.ToString());
        Assert.False(factory.Entra.Form.ContainsKey("resource"));
        Assert.Equal("the-code", factory.Entra.Form["code"]);
        Assert.Equal("the-verifier", factory.Entra.Form["code_verifier"]);
        Assert.Equal(PublicClient, factory.Entra.Form["client_id"]);
    }

    [Fact]
    public async Task Token_wants_a_form()
    {
        var response = await Client().PostAsync("/token", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
