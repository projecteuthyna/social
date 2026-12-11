using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Social.Images;

/// <summary>
/// How to write each part of an image. The guidance is the site API's: it
/// publishes it as the field descriptions of its service OpenAPI document, and
/// the image tools' arguments are described with it, so a rule changed there
/// reaches the agents without a release here. A copy from the last build
/// stands in until the document has been read, and whenever it can't be.
/// </summary>
public sealed class ImageGuidance(IHttpClientFactory clients, TimeProvider time, ILogger<ImageGuidance> logger)
{
    public const string HttpClient = "image-guidance";
    private const string Document = "api/openapi/service.json";
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <summary>The tools whose arguments carry the guidance, and the argument that holds each field.</summary>
    private static readonly string[] Tools = ["make_image", "revise_image"];
    private static readonly (string[] Argument, string[] Field)[] Fields =
    [
        (["about", "jurisdiction"], ["about", "jurisdiction"]),
        (["about", "bill"], ["about", "bill"]),
        (["about", "vote"], ["about", "vote"]),
        (["headline"], ["headline"]),
        (["deck"], ["deck"]),
        (["note"], ["note"]),
        (["picture"], ["picture", "subject"]),
        (["alt"], ["alt"]),
        (["shape"], ["shape"]),
    ];

    private readonly SemaphoreSlim _reading = new(1, 1);
    private JsonNode _fields = Read(Snapshot());
    private DateTimeOffset _readAgainAt = DateTimeOffset.MinValue;

    /// <summary>The tools as listed, with the image tools' arguments described by the current guidance.</summary>
    public async ValueTask<ListToolsResult> DescribeAsync(ListToolsResult listed, CancellationToken cancellationToken)
    {
        if (!listed.Tools.Any(t => Tools.Contains(t.Name)))
        {
            return listed;
        }
        var fields = await CurrentAsync(cancellationToken);
        return new ListToolsResult
        {
            NextCursor = listed.NextCursor,
            Meta = listed.Meta,
            Tools = [.. listed.Tools.Select(t => Tools.Contains(t.Name) ? Describe(t, fields) : t)],
        };
    }

    /// <summary>
    /// A copy of the tool whose arguments read: the API's guidance for the
    /// field, then what the tool itself says about the argument.
    /// </summary>
    private static Tool Describe(Tool tool, JsonNode fields)
    {
        var schema = JsonNode.Parse(tool.InputSchema.GetRawText())!;
        foreach (var (argument, field) in Fields)
        {
            if (Find(schema, argument) is not JsonObject property || Find(fields, field)?["description"] is not JsonValue guidance)
            {
                continue;
            }
            // "Null removes it" is how the API's own body says it; the tools say it their way.
            var text = guidance.GetValue<string>().Replace(" Null removes it.", "");
            property["description"] = property["description"] is JsonValue own ? $"{text} {own.GetValue<string>()}" : text;
        }
        Tidy(schema);
        return new Tool
        {
            Name = tool.Name,
            Title = tool.Title,
            Description = tool.Description,
            InputSchema = JsonSerializer.SerializeToElement(schema),
            OutputSchema = tool.OutputSchema,
            Annotations = tool.Annotations,
            Icons = tool.Icons,
            Meta = tool.Meta,
        };
    }

    /// <summary>
    /// A property its object requires isn't one that can be null. The schema
    /// the server generates says it can, for a required property of an
    /// argument that is itself an object.
    /// </summary>
    private static void Tidy(JsonNode schema)
    {
        if (schema["properties"] is not JsonObject properties)
        {
            return;
        }
        var required = schema["required"] is JsonArray names ? names.Select(n => n?.GetValue<string>()).ToHashSet() : [];
        foreach (var (name, property) in properties)
        {
            if (property is null)
            {
                continue;
            }
            if (required.Contains(name) && property["type"] is JsonArray types
                && types.Select(t => t?.GetValue<string>()).Where(t => t != "null").ToList() is [var only])
            {
                property["type"] = only;
            }
            Tidy(property);
        }
    }

    private static JsonNode? Find(JsonNode schema, string[] path) =>
        path.Aggregate((JsonNode?)schema, (node, name) => node?["properties"]?[name]);

    private async ValueTask<JsonNode> CurrentAsync(CancellationToken cancellationToken)
    {
        if (time.GetUtcNow() < _readAgainAt || !await _reading.WaitAsync(0, cancellationToken))
        {
            return _fields;
        }
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(Patience);
            var document = await clients.CreateClient(HttpClient).GetStringAsync(Document, patience.Token);
            _fields = Read(document);
            _readAgainAt = time.GetUtcNow() + Fresh;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("The image guidance couldn't be read from the API ({Reason}); using the last copy.", e.Message);
            _readAgainAt = time.GetUtcNow() + RetryAfter;
        }
        finally
        {
            _reading.Release();
        }
        return _fields;
    }

    /// <summary>The schema of the body that makes an image, whose properties carry the guidance.</summary>
    private static JsonNode Read(string document) =>
        JsonNode.Parse(document)?["paths"]?["/api/share/images/{id}"]?["put"]?["requestBody"]?["content"]
            ?["application/json"]?["schema"] is JsonObject schema && schema["properties"] is JsonObject
            ? schema.DeepClone()
            : throw new InvalidOperationException("The service document doesn't describe making an image.");

    private static string Snapshot()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Social.Images.service-snapshot.json")
            ?? throw new InvalidOperationException("The service document's copy is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
