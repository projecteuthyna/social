using Microsoft.AspNetCore.Authentication.JwtBearer;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

namespace Social.Mcp;

/// <summary>Who may call the MCP server: holders of an app role on its Entra app.</summary>
public sealed class McpAccessOptions
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string RequiredRole { get; set; } = "Social.Read";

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
    /// 401 that points to the protected-resource metadata, which names Entra as
    /// the authorization server and the scope to ask for. A caller with one but
    /// without the role gets a 403. No keys or shared secrets.
    /// </summary>
    public static IServiceCollection AddMcpAccess(this IServiceCollection services, IConfiguration configuration)
    {
        var access = configuration.GetSection("Mcp").Get<McpAccessOptions>() ?? new McpAccessOptions();
        if (string.IsNullOrWhiteSpace(access.TenantId) || string.IsNullOrWhiteSpace(access.ClientId))
        {
            throw new InvalidOperationException("Mcp:TenantId and Mcp:ClientId must be configured.");
        }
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
                    ScopesSupported = [$"api://{access.ClientId}/access_as_user"],
                    ResourceName = ServerIdentity.Title,
                    ResourceDocumentation = ServerIdentity.Website,
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireRole(access.RequiredRole));
        return services;
    }
}
