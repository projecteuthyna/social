using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Social.Commissioning;
using Social.Mcp;
using Social.Record;

var builder = WebApplication.CreateBuilder(args);
var version = builder.Configuration["VERSION"] ?? "dev";

// The record, read only through Project Euthyna's public API. It can be slow,
// so attempts get time and a retry before the tool gives up.
builder.Services.Configure<RecordOptions>(builder.Configuration.GetSection("Record"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services
    .AddHttpClient<IRecordApi, RecordApi>((services, http) =>
    {
        http.BaseAddress = services.GetRequiredService<IOptions<RecordOptions>>().Value.ApiBaseUrl;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version}");
    })
    .AddStandardResilienceHandler(o =>
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(40);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(90);
    });
builder.Services.AddTransient<BillsThatMoved>();

// The MCP server: stateless, so any request can go to any replica.
builder.Services.AddMcpAccess(builder.Configuration);
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = ServerIdentity.Implementation(version);
        o.ServerInstructions = ServerIdentity.Instructions;
    })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<CommissioningTools>();

// Container Apps ends TLS at its ingress; the resource metadata URL a 401
// points to has to be the public https one.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => new
{
    service = "social",
    description = "Project Euthyna's social media platform",
    version,
    mcp = "/mcp",
});
app.MapGet("/healthz", () => new { status = "ok", version });
app.MapMcpSignIn(app.Services.GetRequiredService<McpAccessOptions>());
app.MapMcp("/mcp").RequireAuthorization(McpAccess.Policy);

app.Run();

public partial class Program;
