using System.Text;

namespace Social.Mcp;

/// <summary>
/// The sign-in endpoints MCP clients need in front of Entra ID.
///
/// Claude and Copilot Studio follow the MCP authorization spec: they register
/// themselves with the authorization server (Dynamic Client Registration),
/// then run the authorization-code flow with PKCE, sending RFC 8707's
/// <c>resource</c> parameter. Entra does neither: it has no registration
/// endpoint, and its v2 token endpoint refuses <c>resource</c> beside a scope
/// (AADSTS9010010). So the service names itself as the authorization server
/// and translates:
///
/// <list type="bullet">
/// <item><c>/.well-known/oauth-authorization-server</c>: metadata naming the endpoints below.</item>
/// <item><c>POST /register</c>: every client gets the same public client,
/// <c>euthyna-social-mcp-client</c>. No secret; PKCE protects the code.</item>
/// <item><c>GET /authorize</c>: a redirect to Entra's, asking for this server's scope.</item>
/// <item><c>POST /token</c>: Entra's, with <c>resource</c> taken out.</item>
/// </list>
///
/// Entra still signs every token and the MCP endpoint still validates it; no
/// token passes through here except on its way back to the client that asked.
/// The Euthyna Newsroom's MCP server does the same.
/// </summary>
public static class McpSignIn
{
    /// <summary>The HTTP client that reaches Entra's token endpoint.</summary>
    public const string EntraClient = "entra";

    /// <summary>
    /// Where the registered clients may send people back to: Claude's
    /// callbacks and Copilot Studio's. Each is also a redirect URI on
    /// <c>euthyna-social-mcp-client</c>, in its public-client platform, or Entra
    /// refuses it.
    /// </summary>
    public static readonly string[] RedirectUris =
    [
        "https://claude.ai/api/mcp/auth_callback",
        "https://claude.ai/oauth/callback",
        "http://localhost/oauth/callback",
        "https://global.consent.azure-apim.net/redirect",
    ];

    public static string Origin(HttpRequest request) => $"{request.Scheme}://{request.Host}";

    public static IEndpointRouteBuilder MapMcpSignIn(this IEndpointRouteBuilder app, McpAccessOptions access)
    {
        var entra = $"https://login.microsoftonline.com/{access.TenantId}/oauth2/v2.0";
        var scope = $"{access.Scope} openid offline_access";

        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest request) =>
        {
            var origin = Origin(request);
            return Results.Json(new
            {
                issuer = origin,
                authorization_endpoint = $"{origin}/authorize",
                token_endpoint = $"{origin}/token",
                registration_endpoint = $"{origin}/register",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "refresh_token" },
                scopes_supported = new[] { access.Scope, "openid", "offline_access" },
                code_challenge_methods_supported = new[] { "S256" },
                token_endpoint_auth_methods_supported = new[] { "none" },
            });
        });

        app.MapPost("/register", () => Results.Json(new
        {
            client_id = access.PublicClientId,
            client_id_issued_at = 0,
            token_endpoint_auth_method = "none",
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            redirect_uris = RedirectUris,
        }, statusCode: StatusCodes.Status201Created));

        // The client's own redirect_uri, state and PKCE challenge go to Entra
        // as they came; the client ID and scope are this server's.
        app.MapGet("/authorize", (HttpRequest request) =>
        {
            var query = request.Query;
            var method = query["code_challenge_method"].ToString();
            var parameters = new Dictionary<string, string?>
            {
                ["client_id"] = access.PublicClientId,
                ["response_type"] = "code",
                ["redirect_uri"] = query["redirect_uri"],
                ["scope"] = scope,
                ["state"] = query["state"],
                ["code_challenge"] = query["code_challenge"],
                ["code_challenge_method"] = string.IsNullOrEmpty(method) ? "S256" : method,
            };
            return Results.Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
                $"{entra}/authorize", parameters.Where(p => !string.IsNullOrEmpty(p.Value))));
        });

        app.MapPost("/token", async (HttpRequest request, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.Json(
                    new { error = "invalid_request", error_description = "The body must be form-encoded." },
                    statusCode: StatusCodes.Status400BadRequest);
            }
            var form = await request.ReadFormAsync(ct);
            var fields = form
                .Where(f => f.Key != "resource")
                .SelectMany(f => f.Value.Select(v => new KeyValuePair<string, string>(f.Key, v ?? "")));

            using var response = await clients.CreateClient(EntraClient)
                .PostAsync($"{entra}/token", new FormUrlEncodedContent(fields), ct);
            return Results.Content(
                await response.Content.ReadAsStringAsync(ct),
                response.Content.Headers.ContentType?.MediaType ?? "application/json",
                Encoding.UTF8,
                (int)response.StatusCode);
        });

        return app;
    }
}
