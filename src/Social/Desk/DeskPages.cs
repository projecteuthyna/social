using Social.Mcp;

namespace Social.Desk;

/// <summary>
/// The Social Desk's pages: one page and its script, built from <c>src/desk</c>
/// into <c>wwwroot/desk</c>, and the two documents the page and Bluesky read
/// before anyone has signed in. Nothing here needs a token, and nothing here
/// holds any of Euthyna's data: the page gets that from <see cref="DeskApi"/>,
/// once the person has signed in.
/// </summary>
public static class DeskPages
{
    /// <summary>What the page may load and reach. Posts' pictures and each account's own Bluesky server are on hosts of their own.</summary>
    private const string ContentPolicy =
        "default-src 'self'; connect-src 'self' https:; img-src 'self' https: data: blob:; media-src https: blob:; " +
        "style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    /// <summary>What a person lets the desk do on their Bluesky account when they add it.</summary>
    public const string BlueskyScope = "atproto transition:generic";

    public static IEndpointRouteBuilder MapDeskPages(this IEndpointRouteBuilder app, McpAccessOptions access, string version)
    {
        // How the page signs a person in to this service: through the service's own
        // sign-in endpoints (see McpSignIn), as the same public client, coming back to /desk/signin.
        app.MapGet("/desk/config.json", (HttpRequest request) => Results.Json(new
        {
            version,
            signIn = new
            {
                clientId = access.PublicClientId,
                scope = $"{access.Scope} openid offline_access",
                redirectUri = $"{McpSignIn.Origin(request)}/desk/signin",
            },
            bluesky = new { clientId = $"{McpSignIn.Origin(request)}/desk/client-metadata.json" },
        }));

        // Who the desk is to Bluesky. A person adding an account signs in at their
        // own Bluesky server, which reads this to learn where to send them back.
        // The browser holds the session that results; the service never sees it.
        app.MapGet("/desk/client-metadata.json", (HttpRequest request) =>
        {
            var origin = McpSignIn.Origin(request);
            return Results.Json(new
            {
                client_id = $"{origin}/desk/client-metadata.json",
                client_name = "Social Desk",
                client_uri = $"{origin}/desk/",
                redirect_uris = new[] { $"{origin}/desk/" },
                scope = BlueskyScope,
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
                application_type = "web",
                dpop_bound_access_tokens = true,
            });
        });

        foreach (var path in new[] { "/desk", "/desk/signin" })
        {
            app.MapGet(path, (HttpContext http, IWebHostEnvironment environment) =>
            {
                // "/desk" and "/desk/" are the same route; the page's addresses are relative to the second.
                if (http.Request.Path.Value == "/desk")
                {
                    return Results.Redirect("/desk/" + http.Request.QueryString);
                }
                var page = environment.WebRootFileProvider.GetFileInfo("desk/index.html");
                if (!page.Exists)
                {
                    return Results.Text("This copy of the service was built without the Social Desk's pages.", statusCode: StatusCodes.Status404NotFound);
                }
                http.Response.Headers.ContentSecurityPolicy = ContentPolicy;
                http.Response.Headers.XContentTypeOptions = "nosniff";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                return Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8");
            });
        }
        return app;
    }
}
