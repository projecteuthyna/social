// Project Euthyna's social media platform. For now the service only describes
// itself: what it is, and the commit its image was built from.

var builder = WebApplication.CreateBuilder(args);
var version = builder.Configuration["VERSION"] ?? "dev";

var app = builder.Build();

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});

app.MapGet("/", () => new
{
    service = "social",
    description = "Project Euthyna's social media platform",
    version,
});

app.MapGet("/healthz", () => new { status = "ok", version });

app.Run();

public partial class Program;
