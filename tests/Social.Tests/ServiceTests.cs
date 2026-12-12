using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Social.Tests;

public sealed class ServiceTests(ServiceTests.Factory factory) : IClassFixture<ServiceTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
            builder.UseSetting("VERSION", "test-sha").UseSetting("Posting:Database:Host", "").UseSetting("Listening:Enabled", "false");
    }

    private sealed record Health(string Status, string Version);
    private sealed record About(string Service, string Description, string Version);

    private readonly HttpClient client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Health_reports_ok_and_the_version_it_was_built_from()
    {
        var response = await client.GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(new Health("ok", "test-sha"), await response.Content.ReadFromJsonAsync<Health>(Ct));
    }

    [Fact]
    public async Task Root_describes_the_service()
    {
        var about = await client.GetFromJsonAsync<About>("/", Ct);

        Assert.Equal("social", about?.Service);
        Assert.Equal("test-sha", about?.Version);
    }

    [Fact]
    public async Task Unknown_paths_are_not_found()
    {
        var response = await client.GetAsync("/nope", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Health_refuses_POST()
    {
        var response = await client.PostAsync("/healthz", null, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public void The_image_client_is_put_together_from_configuration()
    {
        using var scope = factory.Services.CreateScope();

        Assert.IsType<Social.Images.ShareImagesApi>(scope.ServiceProvider.GetRequiredService<Social.Images.IShareImagesApi>());
        Assert.Equal(
            "api://3603601c-b425-4f0a-bfd6-19226a85e0ec/.default",
            scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Social.Images.ImagesOptions>>().Value.Scope);
    }
}
