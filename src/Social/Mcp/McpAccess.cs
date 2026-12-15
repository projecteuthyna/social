using Microsoft.AspNetCore.Authentication.JwtBearer;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

namespace Social.Mcp;

/// <summary>
/// The app roles on the server's Entra app. Connecting takes any one of them,
/// and each tool asks for its own.
/// </summary>
public static class McpRoles
{
    /// <summary>The tools that read: the record, our accounts, our outbox and our posts, and members' accounts.</summary>
    public const string Read = "Social.Read";

    /// <summary>The tools that make images and set a story's card.</summary>
    public const string ImagesWrite = "Social.Images.Write";

    /// <summary>The tools that act on our social accounts.</summary>
    public const string PostsWrite = "Social.Posts.Write";

    /// <summary>The tools that change the social accounts we hold for members, which their pages draw from.</summary>
    public const string MembersWrite = "Social.Members.Write";

    public static readonly string[] All = [Read, ImagesWrite, PostsWrite, MembersWrite];
}

/// <summary>Who may call the MCP server: holders of an app role on its Entra app.</summary>
public sealed class McpAccessOptions
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";

    /// <summary>
    /// The public client every MCP client signs in through,
    /// <c>euthyna-social-mcp-client</c> (see <see cref="McpSignIn"/>).
    /// </summary>
    public string PublicClientId { get; set; } = "";

    public string Scope => $"api://{ClientId}/access_as_user";

    /// <summary>
    /// The MCP endpoint's public URL. Left unset, it's the URL the client
    /// connected to, so the service answers the same under any hostname.
    /// </summary>
    public Uri? Resource { get; set; }
}

public static class McpAccess
{
    public const string Policy = "McpAccess";

    /// <summary>
    /// Entra ID bearer tokens for the MCP endpoint. A caller without one gets a
    /// 401 that points to the protected-resource metadata, which names this
    /// service as the authorization server (its sign-in endpoints stand in
    /// front of Entra's, see <see cref="McpSignIn"/>) and the scope to ask for.
    /// A caller with one but without any of the roles gets a 403; with one,
    /// they see and can call the tools their roles cover. No keys or shared
    /// secrets.
    /// </summary>
    public static IServiceCollection AddMcpAccess(this IServiceCollection services, IConfiguration configuration)
    {
        var access = configuration.GetSection("Mcp").Get<McpAccessOptions>() ?? new McpAccessOptions();
        if (string.IsNullOrWhiteSpace(access.TenantId) || string.IsNullOrWhiteSpace(access.ClientId)
            || string.IsNullOrWhiteSpace(access.PublicClientId))
        {
            throw new InvalidOperationException("Mcp:TenantId, Mcp:ClientId and Mcp:PublicClientId must be configured.");
        }
        services.AddSingleton(access);
        services.AddHttpClient(McpSignIn.EntraClient);
        var authority = $"https://login.microsoftonline.com/{access.TenantId}/v2.0";

        services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(o =>
            {
                o.Authority = authority;
                o.MapInboundClaims = false;
                o.TokenValidationParameters.ValidAudiences = [access.ClientId, $"api://{access.ClientId}"];
                // Entra issues v1 or v2 tokens depending on the app's manifest.
                o.TokenValidationParameters.ValidIssuers =
                    [authority, $"https://sts.windows.net/{access.TenantId}/"];
                o.TokenValidationParameters.RoleClaimType = "roles";
                o.TokenValidationParameters.NameClaimType = "name";
            })
            .AddMcp(o =>
            {
                o.ResourceMetadata = new ProtectedResourceMetadata
                {
                    Resource = access.Resource?.ToString(),
                    AuthorizationServers = [authority],
                    ScopesSupported = [access.Scope],
                    ResourceName = ServerIdentity.Title,
                    ResourceDocumentation = ServerIdentity.Website,
                };
                // The authorization server is this service, under whichever
                // hostname the client reached it by.
                o.Events.OnResourceMetadataRequest = context =>
                {
                    var metadata = context.ResourceMetadata
                        ?? throw new InvalidOperationException("The resource metadata is not configured.");
                    context.ResourceMetadata = new ProtectedResourceMetadata
                    {
                        Resource = metadata.Resource,
                        AuthorizationServers = [McpSignIn.Origin(context.Request)],
                        ScopesSupported = metadata.ScopesSupported,
                        ResourceName = metadata.ResourceName,
                        ResourceDocumentation = metadata.ResourceDocumentation,
                    };
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireRole(McpRoles.All));
        return services;
    }
}
