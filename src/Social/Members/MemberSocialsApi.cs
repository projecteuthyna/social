using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Social.Members;

/// <summary>
/// The site API's service endpoints for members' social accounts: the list of
/// accounts we hold for each member, which the member's page draws from. The
/// API keeps the list and logs every change; nothing is kept here.
/// </summary>
public interface IMemberSocialsApi
{
    Task<MemberSocialsPage> ReadAsync(MemberSocialsQuery query, CancellationToken cancellationToken);

    /// <summary>Adds each account. One already held for its member is left as it is and comes back as held.</summary>
    Task<IReadOnlyList<MemberSocialOutcome>> AddAsync(IReadOnlyList<NewMemberSocial> accounts, CancellationToken cancellationToken);

    /// <summary>Changes the fields each change gives and no others. An empty note removes the note.</summary>
    Task<IReadOnlyList<MemberSocialOutcome>> UpdateAsync(IReadOnlyList<MemberSocialChange> changes, CancellationToken cancellationToken);

    Task<IReadOnlyList<MemberSocialOutcome>> RemoveAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);
}

public sealed class MemberSocialsApi(HttpClient http) : IMemberSocialsApi
{
    /// <summary>The most items one call to add, update or remove takes.</summary>
    public const int MostItems = 100;

    private const string Path = "api/members/socials";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task<MemberSocialsPage> ReadAsync(MemberSocialsQuery query, CancellationToken cancellationToken)
    {
        var asked = new StringBuilder();
        void Ask(string name, string? value)
        {
            if (value is not null)
            {
                asked.Append(asked.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
            }
        }
        Ask("code", query.Code);
        foreach (var member in query.Members ?? [])
        {
            Ask("member", member);
        }
        Ask("name", query.Name);
        Ask("address", query.Address);
        Ask("platform", query.Platform);
        Ask("kind", query.Kind);
        Ask("canShow", query.CanShow switch { true => "true", false => "false", null => null });
        Ask("missing", query.Missing ? "true" : null);
        Ask("limit", query.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Ask("cursor", query.Cursor);
        return Send<MemberSocialsPage>(HttpMethod.Get, Path + asked, null, cancellationToken);
    }

    public async Task<IReadOnlyList<MemberSocialOutcome>> AddAsync(
        IReadOnlyList<NewMemberSocial> accounts, CancellationToken cancellationToken) =>
        (await Send<Outcomes>(HttpMethod.Post, Path, JsonContent.Create(new { accounts }, options: Json), cancellationToken)).Results;

    public async Task<IReadOnlyList<MemberSocialOutcome>> UpdateAsync(
        IReadOnlyList<MemberSocialChange> changes, CancellationToken cancellationToken) =>
        (await Send<Outcomes>(HttpMethod.Patch, Path, JsonContent.Create(new { changes }, options: Json), cancellationToken)).Results;

    public async Task<IReadOnlyList<MemberSocialOutcome>> RemoveAsync(
        IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        (await Send<Outcomes>(HttpMethod.Post, Path + "/remove", JsonContent.Create(new { ids }, options: Json), cancellationToken)).Results;

    private async Task<T> Send<T>(HttpMethod method, string path, HttpContent? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new InvalidOperationException($"The API returned nothing for {path}.");
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new MemberSocialsAccessException(response.StatusCode);
        }
        try
        {
            if (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken) is { } problem
                && problem["code"]?.GetValueKind() == JsonValueKind.String)
            {
                throw new MemberSocialsProblem(problem);
            }
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MemberSocialsNotThereException();
        }
        throw new HttpRequestException($"The API answered {(int)response.StatusCode}.", null, response.StatusCode);
    }

    private sealed record Outcomes(IReadOnlyList<MemberSocialOutcome> Results);
}

/// <summary>The API didn't accept the service's identity: the role or its assignment is missing.</summary>
public sealed class MemberSocialsAccessException(HttpStatusCode status)
    : Exception($"The API answered {(int)status} to the service's identity.");

/// <summary>The API has no such call: this part of it isn't deployed where the service is pointed.</summary>
public sealed class MemberSocialsNotThereException() : Exception("The API has no such call.");

/// <summary>The API refused a whole request: RFC 9457 problem details with a stable code.</summary>
public sealed class MemberSocialsProblem(JsonObject problem)
    : Exception(MemberSocialRefusal.From(problem).Title)
{
    public MemberSocialRefusal Refusal { get; } = MemberSocialRefusal.From(problem);
}

/// <summary>Why the API refused a request or one item of it.</summary>
public sealed record MemberSocialRefusal(string Code, string Title, string? Field = null)
{
    public static MemberSocialRefusal From(JsonObject problem)
    {
        string? Text(string name) =>
            problem[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        var code = Text("code") ?? "unknown";
        return new MemberSocialRefusal(code, Text("title") ?? code, Text("field"));
    }
}

// The API's shapes.

/// <summary>
/// What to read. Members are named by <see cref="Code"/> and
/// <see cref="Members"/>, by <see cref="Name"/>, or by an account's
/// <see cref="Address"/>; a code alone is the whole jurisdiction. With
/// <see cref="Missing"/>, the answer is the sitting members who hold no
/// account that fits the other filters, in the jurisdiction or everywhere.
/// </summary>
public sealed record MemberSocialsQuery(
    string? Code = null, IReadOnlyList<string>? Members = null, string? Name = null, string? Address = null,
    string? Platform = null, string? Kind = null, bool? CanShow = null, bool Missing = false, string? Cursor = null,
    int? Limit = null);

/// <summary>
/// One page of members. <see cref="Sitting"/> counts the jurisdiction's
/// sitting members when the read named a jurisdiction, and
/// <see cref="Total"/> the members the read covers on all its pages.
/// </summary>
public sealed record MemberSocialsPage(int? Sitting, int Total, IReadOnlyList<MemberWithSocials> Members, string? Next);

public sealed record MemberWithSocials(
    string Code, string MemberId, string Name, string? Chamber, string? District, string? Website, bool Current,
    IReadOnlyList<MemberSocial> Accounts);

/// <summary>An account we hold for a member. <see cref="CanShow"/> says it is OK to display; the site decides whether it does.</summary>
public sealed record MemberSocial(
    string Id, string Platform, string Address, string? Handle, string Kind, bool CanShow, string? Note,
    DateTimeOffset Added, DateTimeOffset Changed);

public sealed record NewMemberSocial(string Code, string MemberId, string Address, string Kind, bool CanShow, string? Note);

public sealed record MemberSocialChange(
    string Id, string? Address = null, string? Kind = null, bool? CanShow = null, string? Note = null);

public sealed record MemberRef(string Code, string MemberId, string? Name);

/// <summary>
/// What became of one item of a request, in the order the items were sent.
/// On an account already held, <see cref="NotApplied"/> names what was sent
/// that differs from what we hold: kind, canShow or note.
/// </summary>
public sealed record MemberSocialOutcome(
    string Status, MemberRef? Member, MemberSocial? Account, JsonObject? Problem, IReadOnlyList<string>? NotApplied = null)
{
    public const string Added = "added";
    public const string Held = "held";
    public const string Changed = "changed";
    public const string Removed = "removed";
    public const string Refused = "refused";
}
