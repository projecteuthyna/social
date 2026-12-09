using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Social.Record;

/// <summary>
/// Project Euthyna's public API: the record and the stories published from it.
/// The social service reads Euthyna's data only through this API.
/// </summary>
public interface IRecordApi
{
    /// <summary>The most recent <paramref name="voteDays"/> days that had roll calls, newest first.</summary>
    Task<VoteLedger> GetVotesAsync(int voteDays, CancellationToken cancellationToken);

    /// <summary>A page of the bills at one stage, most recent action first.</summary>
    Task<LegislationPage> GetLegislationAsync(string stage, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>One bill, or null when the record has no such bill.</summary>
    Task<BillDetail?> GetBillAsync(string billRef, CancellationToken cancellationToken);

    /// <summary>Published stories that cite a bill, newest first.</summary>
    Task<CitingPosts> GetBillCitingPostsAsync(string billRef, CancellationToken cancellationToken);

    /// <summary>Published stories that cite a roll call, newest first.</summary>
    Task<CitingPosts> GetVoteCitingPostsAsync(string voteRef, CancellationToken cancellationToken);
}

public sealed class RecordApi(HttpClient http) : IRecordApi
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private const int CitingPostsPage = 100;

    public async Task<VoteLedger> GetVotesAsync(int voteDays, CancellationToken cancellationToken) =>
        await Get<VoteLedger>($"api/record/votes?days={voteDays}", cancellationToken);

    public async Task<LegislationPage> GetLegislationAsync(
        string stage, int offset, int limit, CancellationToken cancellationToken) =>
        await Get<LegislationPage>(
            $"api/record/legislation?sort=recent-action&stage={Uri.EscapeDataString(stage)}&offset={offset}&limit={limit}",
            cancellationToken);

    public async Task<BillDetail?> GetBillAsync(string billRef, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(
            $"api/record/legislation/{Uri.EscapeDataString(billRef)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<BillDetail>(Json, cancellationToken);
    }

    // A bill or vote cited by more stories than one page holds is far past
    // needing more coverage; the first page is enough to show that.
    public async Task<CitingPosts> GetBillCitingPostsAsync(string billRef, CancellationToken cancellationToken) =>
        await Get<CitingPosts>(
            $"api/record/legislation/{Uri.EscapeDataString(billRef)}/citing-posts?limit={CitingPostsPage}", cancellationToken);

    public async Task<CitingPosts> GetVoteCitingPostsAsync(string voteRef, CancellationToken cancellationToken) =>
        await Get<CitingPosts>(
            $"api/record/votes/{Uri.EscapeDataString(voteRef)}/citing-posts?limit={CitingPostsPage}", cancellationToken);

    private async Task<T> Get<T>(string path, CancellationToken cancellationToken) =>
        await http.GetFromJsonAsync<T>(path, Json, cancellationToken)
        ?? throw new InvalidOperationException($"The record API returned nothing for {path}.");
}

// The API's shapes, holding only the fields the social service uses.

public sealed record VoteLedger(IReadOnlyList<VoteDay> Days);

public sealed record VoteDay(DateOnly Date, IReadOnlyList<VoteSubject> Subjects);

public sealed record VoteSubject(
    string? Cite, string? BillExternalId, string? Title, IReadOnlyList<LedgerVote> Votes);

public sealed record LedgerVote(
    string VoteExternalId, string? Chamber, string? Question, string? Result, int? Yea, int? Nay);

public sealed record LegislationPage(
    IReadOnlyList<LegislationItem> Items, int Total, IReadOnlyList<StageBand>? StageBand);

public sealed record StageBand(string Key, string Label);

public sealed record LegislationItem(
    string BillExternalId, string? DisplayId, string? Title, string? StageKey,
    DateOnly? LatestActionDate, string? LatestActionText);

public sealed record BillDetail(
    string BillExternalId, string? Title, string? StageKey, DateOnly? LatestActionDate,
    string? LatestActionText, IReadOnlyList<TimelineEntry>? Timeline, IReadOnlyList<BillDocument>? Documents);

public sealed record TimelineEntry(string Kind, DateOnly Date, TimelineAction? Action, TimelineVote? Vote);

public sealed record TimelineAction(string? Text, string? Chamber);

public sealed record TimelineVote(string VoteExternalId);

public sealed record BillDocument(string? Group, string? Title, DateOnly? Date, bool IsLatest);

public sealed record CitingPosts(IReadOnlyList<CitingPost> Items, int Total);

public sealed record CitingPost(string Slug, string? Title, DateTimeOffset? PublishedAt);
