using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Social.Images;
using Xunit;

namespace Social.Tests;

/// <summary>The client for the site API's image endpoints, over made-up answers in the contract's shapes.</summary>
public sealed class ShareImagesApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Guid Id = Guid.Parse("7d3e9a52-c1b0-4f6e-9a1b-2c3d4e5f6a7b");

    private const string Ready = """
        {"image":"7d3e9a52-c1b0-4f6e-9a1b-2c3d4e5f6a7b","status":"ready","version":"3f9c1e0a7b42","shape":"link-card",
         "about":{"jurisdiction":"us","bill":"hr-119-9001","vote":null},"eyebrow":"Bill · H.R. 9001 · December 8, 2026",
         "headline":"A made-up\nheadline.","deck":null,"note":"A made-up note.","alt":"Made-up alt.",
         "picture":{"id":"9a1b2c3d4e5f","subject":"A made-up thing.","url":"https://store.example.test/pictures/9a1b2c3d4e5f.png"},
         "previewUrl":"https://site.example.test/share/image/7d3e9a52/3f9c1e0a7b42",
         "stored":{"url":"https://store.example.test/images/7d3e9a52/335c.png","sha256":"335c","width":1200,"height":630,"bytes":412883},
         "warnings":[],"cardOf":["made-up-story"],"failure":null}
        """;

    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(string Method, string Path, string? Body, string? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method.Method, request.RequestUri!.PathAndQuery,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static (ShareImagesApi Api, Canned Handler) Api(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new Canned(status, body);
        return (new ShareImagesApi(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") }), handler);
    }

    [Fact]
    public async Task Makes_an_image_under_the_id_given_leaving_out_what_wasnt()
    {
        var (api, handler) = Api(Ready);

        var image = await api.MakeAsync(
            Id, new NewImage(new ImageAbout("us", Bill: "hr-119-9001"), "A made-up\nheadline.", null, "A made-up note.",
                "Made-up alt.", new NewPicture("A made-up thing."), null), Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("PUT", $"/api/share/images/{Id}"), (request.Method, request.Path));
        Assert.Equal(
            """{"about":{"jurisdiction":"us","bill":"hr-119-9001"},"headline":"A made-up\nheadline.","note":"A made-up note.","alt":"Made-up alt.","picture":{"subject":"A made-up thing."}}""",
            request.Body);
        Assert.Equal(ShareImage.Ready, image.Status);
        Assert.Equal("9a1b2c3d4e5f", image.Picture?.Id);
        Assert.Equal(412883, image.Stored?.Bytes);
        Assert.Equal(["made-up-story"], image.CardOf);
    }

    [Fact]
    public async Task A_revision_keeps_its_nulls_since_null_removes()
    {
        var (api, handler) = Api(Ready);

        await api.ReviseAsync(Id, new JsonObject { ["headline"] = "Another.", ["deck"] = null }, Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(("PATCH", $"/api/share/images/{Id}"), (request.Method, request.Path));
        Assert.Equal("""{"headline":"Another.","deck":null}""", request.Body);
    }

    [Fact]
    public async Task A_redraw_names_the_picture_or_null()
    {
        var (api, handler) = Api(Ready);

        await api.RedrawAsync(Id, "9a1b2c3d4e5f", Ct);
        await api.RedrawAsync(Id, null, Ct);

        Assert.Equal(("POST", $"/api/share/images/{Id}/redraw", """{"replaces":"9a1b2c3d4e5f"}"""),
            (handler.Requests[0].Method, handler.Requests[0].Path, handler.Requests[0].Body));
        Assert.Equal("""{"replaces":null}""", handler.Requests[1].Body);
    }

    [Fact]
    public async Task Sets_and_reads_a_storys_card()
    {
        var (api, handler) = Api("""
            {"published":true,"shareImage":{"url":"https://store.example.test/images/a.png","width":1200,"height":630,"alt":"Made-up alt."},
             "image":"7d3e9a52-c1b0-4f6e-9a1b-2c3d4e5f6a7b","version":"3f9c1e0a7b42","carried":false,"notCarriedBecause":"about_not_cited"}
            """);

        var set = await api.SetStoryCardAsync("made-up story", Id, "3f9c1e0a7b42", Ct);
        var card = await api.GetStoryCardAsync("made-up-story", Ct);

        Assert.Equal(("PUT", "/api/stories/made-up%20story/card", $$"""{"image":"{{Id}}","version":"3f9c1e0a7b42"}"""),
            (handler.Requests[0].Method, handler.Requests[0].Path, handler.Requests[0].Body));
        Assert.True(set.Published);
        Assert.Equal(("GET", "/api/stories/made-up-story/card"), (handler.Requests[1].Method, handler.Requests[1].Path));
        Assert.Equal((Id, false, "about_not_cited"), (card.Image, card.Carried, card.NotCarriedBecause));
    }

    [Fact]
    public async Task A_refusal_carries_its_code_and_facts()
    {
        var (api, _) = Api("""
            {"type":"https://projecteuthyna.com/problems/daily_drawing_cap","title":"Today's drawings are used up.",
             "status":429,"code":"daily_drawing_cap","cap":12,"resetsAt":"2026-12-11T00:00:00Z"}
            """, HttpStatusCode.TooManyRequests);

        var problem = await Assert.ThrowsAsync<ShareImageProblem>(() => api.GetAsync(Id, Ct));

        Assert.Equal((429, "daily_drawing_cap", "Today's drawings are used up."), (problem.Status, problem.Code, problem.Title));
        Assert.Equal(["cap", "resetsAt"], problem.Facts.Keys.Order());
        Assert.Equal(("12", "2026-12-11T00:00:00Z"), (problem.Fact("cap"), problem.Fact("resetsAt")));
    }

    [Fact]
    public async Task An_identity_the_API_wont_take_is_its_own_failure()
    {
        var (api, _) = Api("", HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<ShareImagesAccessException>(() => api.GetAsync(Id, Ct));
    }

    [Fact]
    public async Task An_answer_that_isnt_one_of_the_APIs_refusals_is_a_failed_request()
    {
        var (api, _) = Api("<html>Bad gateway</html>", HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.GetAsync(Id, Ct));
    }

    private sealed class MadeUpIdentity : TokenCredential
    {
        public List<string[]> Asked { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Asked.Add(requestContext.Scopes);
            return new AccessToken("made-up-token", DateTimeOffset.MaxValue);
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    [Fact]
    public async Task Calls_are_signed_with_the_identitys_token_for_the_API()
    {
        var identity = new MadeUpIdentity();
        var handler = new Canned(HttpStatusCode.OK, Ready);
        var api = new ShareImagesApi(new HttpClient(new ApiTokenHandler(identity, "api://made-up/.default") { InnerHandler = handler })
        {
            BaseAddress = new Uri("https://example.test/"),
        });

        await api.GetAsync(Id, Ct);

        Assert.Equal(["api://made-up/.default"], Assert.Single(identity.Asked));
        Assert.Equal("Bearer made-up-token", Assert.Single(handler.Requests).Authorization);
    }

    // The guidance.

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://example.test/") };
    }

    private sealed class Document : HttpMessageHandler
    {
        public string? Headline { get; set; }
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            Assert.Equal("/api/openapi/service.json", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Headline is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new JsonObject
                    {
                        ["paths"] = new JsonObject { ["/api/share/images/{id}"] = new JsonObject { ["put"] = new JsonObject {
                            ["requestBody"] = new JsonObject { ["content"] = new JsonObject { ["application/json"] = new JsonObject {
                                ["schema"] = new JsonObject { ["properties"] = new JsonObject {
                                    ["headline"] = new JsonObject { ["description"] = Headline } } } } } } } } },
                    }.ToJsonString()),
                });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ListToolsResult Listed() => new()
    {
        Tools =
        [
            new Tool
            {
                Name = "make_image",
                InputSchema = JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["headline"] = new JsonObject { ["type"] = "string" } },
                }),
            },
        ],
    };

    private static string Headline(ListToolsResult listed) => listed.Tools.Single().InputSchema
        .GetProperty("properties").GetProperty("headline").GetProperty("description").GetString()!;

    [Fact]
    public async Task The_guidance_follows_the_API_and_falls_back_to_the_last_copy()
    {
        var document = new Document();
        var clock = new Clock();
        var guidance = new ImageGuidance(new Clients(document), clock, NullLogger<ImageGuidance>.Instance);

        // The API can't be read: the build's copy.
        Assert.StartsWith("Stops the scroll.", Headline(await guidance.DescribeAsync(Listed(), Ct)));

        // It can, a minute later: the API's words.
        document.Headline = "A rule the API changed.";
        Assert.StartsWith("Stops the scroll.", Headline(await guidance.DescribeAsync(Listed(), Ct)));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal("A rule the API changed.", Headline(await guidance.DescribeAsync(Listed(), Ct)));

        // It is read again only after a while, and a failed read keeps the last words.
        var reads = document.Reads;
        await guidance.DescribeAsync(Listed(), Ct);
        Assert.Equal(reads, document.Reads);
        document.Headline = null;
        clock.Now += TimeSpan.FromMinutes(11);
        Assert.Equal("A rule the API changed.", Headline(await guidance.DescribeAsync(Listed(), Ct)));
        Assert.Equal(reads + 1, document.Reads);
    }
}
