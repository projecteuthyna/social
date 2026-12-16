using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Social.Commissioning;
using Social.Desk;
using Npgsql;
using Social.Images;
using Social.Listening;
using Social.Mcp;
using Social.Members;
using Social.Posting;
using Social.Posting.Platforms;
using Social.Record;
using Social.Storage;

var builder = WebApplication.CreateBuilder(args);
var version = builder.Configuration["VERSION"] ?? "dev";

// The record, read through Project Euthyna's public API. It can be slow,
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

// Images and a story's card, through the site API's service endpoints. The
// service signs in to them as its managed identity. Every call is safe to
// repeat, so a retry draws nothing twice; a cap on drawing (429) is an answer
// and is not retried.
builder.Services.Configure<ImagesOptions>(builder.Configuration.GetSection("Images"));
builder.Services.AddSingleton<TokenCredential>(_ =>
    builder.Configuration["AZURE_CLIENT_ID"] is { Length: > 0 } clientId
        ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId))
        : new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
builder.Services.AddTransient(services => new ApiTokenHandler(
    services.GetRequiredService<TokenCredential>(),
    services.GetRequiredService<IOptions<ImagesOptions>>().Value.Scope));
builder.Services
    .AddHttpClient<IShareImagesApi, ShareImagesApi>((services, http) =>
    {
        http.BaseAddress = services.GetRequiredService<IOptions<ImagesOptions>>().Value.ApiBaseUrl;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version}");
    })
    .AddHttpMessageHandler<ApiTokenHandler>()
    .AddStandardResilienceHandler(o =>
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(40);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(90);
        o.Retry.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != System.Net.HttpStatusCode.TooManyRequests
            && HttpClientResiliencePredicates.IsTransient(args.Outcome));
        o.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != System.Net.HttpStatusCode.TooManyRequests
            && HttpClientResiliencePredicates.IsTransient(args.Outcome));
    });
builder.Services.AddHttpClient(ImageGuidance.HttpClient, (services, http) =>
{
    http.BaseAddress = services.GetRequiredService<IOptions<ImagesOptions>>().Value.ApiBaseUrl;
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version}");
});
builder.Services.AddSingleton<ImageGuidance>();

// Members' social accounts, kept by the site's API and read and changed
// through its service endpoints, signed in to as for images. A call that
// changes something is sent once: what a retry would do can't be told here.
builder.Services
    .AddHttpClient<IMemberSocialsApi, MemberSocialsApi>((services, http) =>
    {
        http.BaseAddress = services.GetRequiredService<IOptions<ImagesOptions>>().Value.ApiBaseUrl;
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version}");
    })
    .AddHttpMessageHandler<ApiTokenHandler>()
    .AddStandardResilienceHandler(o =>
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(40);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(90);
        o.Retry.DisableForUnsafeHttpMethods();
    });

// Posting. An agent asks for a post and the service sends it: requests are
// kept in Postgres, and one sender works through them. The platforms'
// credentials are read from the key vault as the managed identity. None of
// the platform clients retries on its own: a post must not go out twice.
builder.Services.Configure<PostingOptions>(builder.Configuration.GetSection("Posting"));
builder.Services.AddSingleton<ISecretStore, KeyVaultSecrets>();
foreach (var client in new[] { LinkCards.HttpClient, Bluesky.HttpClient, Facebook.HttpClient, Threads.HttpClient })
{
    builder.Services.AddHttpClient(client, http =>
    {
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version} (+https://projecteuthyna.com)");
    })
    // A token refresh carries the token in its URL, so these clients' requests are never logged.
    .RemoveAllLoggers();
}
builder.Services.AddSingleton<ILinkCards, LinkCards>();
builder.Services.AddSingleton<Bluesky>();
builder.Services.AddSingleton<IPlatform>(services => services.GetRequiredService<Bluesky>());
builder.Services.AddSingleton<IPlatform, Facebook>();
builder.Services.AddSingleton<IPlatform, Threads>();
// The service's one database. With none configured, everything is kept in memory.
builder.Services.AddSingleton(services =>
{
    var database = services.GetRequiredService<IOptions<PostingOptions>>().Value.Database;
    return new SocialDatabase(database.Host.Length == 0 && database.ConnectionString.Length == 0
        ? null
        : PostgresSchema.Connect(database, services.GetRequiredService<TokenCredential>()));
});
builder.Services.AddSingleton<IOutboxStore>(services =>
    services.GetRequiredService<SocialDatabase>().Source is { } source ? new PostgresOutboxStore(source) : new InMemoryOutboxStore());
builder.Services.AddSingleton<Outbox>();
builder.Services.AddHostedService<Sender>();

// Listening. One reader takes every post from Bluesky's Jetstream. The ones
// tagged English, or with no language tag, go to the archive in blob
// storage, written as the managed identity;
// the posts of the accounts on our follow list go on the Euthyna Feed, which
// Bluesky reads from this service.
builder.Services.Configure<ListeningOptions>(builder.Configuration.GetSection("Listening"));
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient(DidKeys.HttpClient, http =>
{
    http.Timeout = TimeSpan.FromSeconds(10);
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"euthyna-social/{version} (+https://projecteuthyna.com)");
});
builder.Services.AddSingleton<IListeningStore>(services =>
    services.GetRequiredService<SocialDatabase>().Source is { } source ? new PostgresListeningStore(source) : new InMemoryListeningStore());
builder.Services.AddSingleton<IArchiveStore>(services =>
    services.GetRequiredService<IOptions<ListeningOptions>>().Value.ArchiveContainer switch
    {
        null => new DiscardedArchive(),
        { IsFile: true } folder => new FolderArchive(folder.LocalPath),
        var container => new BlobArchive(container, services.GetRequiredService<TokenCredential>()),
    });
builder.Services.AddSingleton<ArchiveWriter>();
builder.Services.AddSingleton<ListeningStatus>();
builder.Services.AddSingleton<Listener>();
builder.Services.AddSingleton<IDidKeys, DidKeys>();
builder.Services.AddSingleton<FeedViewers>();
builder.Services.AddSingleton<Feed>();
// Scoring: an embedding model in the process reads each post on the feed and
// says whether it is like what the feed is for. Nothing is filtered by it yet.
builder.Services.AddSingleton<IEmbedder, OnnxEmbedder>();
builder.Services.AddSingleton<Scorer>();
builder.Services.AddHostedService<ScoringWorker>();
builder.Services.AddHostedService<JetstreamReader>();

// The MCP server: stateless, so any request can go to any replica.
builder.Services.AddMcpAccess(builder.Configuration);
// The Social Desk: the pages a person works in, and what they ask the service for.
builder.Services.AddDesk(builder.Configuration);
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = ServerIdentity.Implementation(version);
        o.ServerInstructions = ServerIdentity.Instructions;
    })
    .WithHttpTransport(o => o.Stateless = true)
    .AddAuthorizationFilters()
    .WithTools<CommissioningTools>()
    .WithTools<ImageTools>()
    .WithTools<OutboxReadTools>()
    .WithTools<CheckTools>()
    .WithTools<PostingTools>()
    .WithTools<ListeningReadTools>()
    .WithTools<ListeningWriteTools>()
    .WithTools<MemberSocialsReadTools>()
    .WithTools<MemberSocialsWriteTools>()
    // The image tools' arguments are described by the API's own guidance.
    .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        await context.Services!.GetRequiredService<ImageGuidance>()
            .DescribeAsync(await next(context, cancellationToken), cancellationToken)));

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
    // The desk's script, styles and fonts may be kept, and are checked on each use; nothing else is.
    context.Response.Headers.CacheControl = context.Request.Path.StartsWithSegments("/desk/assets") ? "no-cache" : "no-store";
    await next(context);
});
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => new
{
    service = "social",
    description = "Project Euthyna's social media platform",
    version,
    mcp = "/mcp",
    desk = "/desk/",
});
app.MapGet("/healthz", () => new { status = "ok", version });
app.MapFeed();
app.MapMcpSignIn(app.Services.GetRequiredService<McpAccessOptions>());
app.MapDeskPages(app.Services.GetRequiredService<McpAccessOptions>(), version);
app.MapDeskApi();
app.MapMcp("/mcp").RequireAuthorization(McpAccess.Policy);

app.Run();

public partial class Program;

/// <summary>The service's Postgres database, or none: then everything is kept in memory.</summary>
public sealed record SocialDatabase(NpgsqlDataSource? Source);
