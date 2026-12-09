using Microsoft.Extensions.Options;
using Social.Record;

namespace Social.Commissioning;

/// <summary>Where the record's API and site are.</summary>
public sealed class RecordOptions
{
    public Uri ApiBaseUrl { get; set; } = new("https://projecteuthyna.com/");
    public Uri SiteBaseUrl { get; set; } = new("https://projecteuthyna.com/");
}

/// <summary>
/// The bills in Congress that moved recently, closest to becoming law first:
/// what Wren commissions stories from. See docs/design/commissioning.md.
/// </summary>
public sealed class BillsThatMoved(IRecordApi api, IOptions<RecordOptions> options, TimeProvider time)
{
    public const int DefaultDays = 7;
    public const int MaxDays = 31;
    public const int DefaultLimit = 25;
    public const int MaxLimit = 100;

    private const string Jurisdiction = "us";
    private const int ListPageSize = 100;
    private const int MaxListPagesPerStage = 40;
    private const int Concurrency = 8;

    /// <summary>The record's stages, closest to becoming law first.</summary>
    private static readonly string[] StageOrder =
    [
        "became_law",
        "with_president",
        "resolving_differences",
        "on_floor_other",
        "in_committee_other",
        "on_floor_origin",
        "in_committee_origin",
    ];

    /// <summary>
    /// Most bills are introduced and referred and go no further; that stage is
    /// read only when the stages above it don't fill the list.
    /// </summary>
    private const string BulkStage = "in_committee_origin";

    private readonly Uri site = options.Value.SiteBaseUrl;

    public async Task<BillsThatMovedResult> FindAsync(
        int days, bool withTextOnly, int limit, CancellationToken cancellationToken)
    {
        if (days is < 1 or > MaxDays)
        {
            throw new ArgumentOutOfRangeException(nameof(days), days, $"days must be from 1 to {MaxDays}.");
        }
        if (limit is < 1 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"limit must be from 1 to {MaxLimit}.");
        }

        var to = TodayInWashington();
        var from = to.AddDays(-(days - 1));

        // Calls are slow and independent, so the first page of each stage and the
        // records of bills with roll calls are fetched together, a few at a time.
        // Whatever is still running when the list is full is abandoned.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var search = new Search(api, from, to, stop.Token);
        try
        {
            // A day with votes is a calendar day, so the last `days` days with
            // votes reach back at least to the window's start.
            var votesTask = search.Call(ct => api.GetVotesAsync(days, ct));
            var firstPages = StageOrder
                .Where(stage => stage != BulkStage)
                .ToDictionary(stage => stage, stage => search.Call(ct => api.GetLegislationAsync(stage, 0, ListPageSize, ct)));

            var voted = VotedOn(await votesTask, from, to);
            foreach (var candidate in voted.Values)
            {
                candidate.StartDetail(search);
            }

            var chosen = new List<(Candidate Candidate, MovedBill Bill)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var truncated = false;
            foreach (var stage in StageOrder.Append(null))
            {
                // Bills with roll calls in the window, placed by their own record.
                var votedAtStage = new List<Candidate>();
                foreach (var candidate in voted.Values)
                {
                    if (!seen.Contains(candidate.Ref)
                        && KnownStage((await candidate.DetailAsync(search))?.StageKey) == stage)
                    {
                        votedAtStage.Add(candidate);
                    }
                }

                await foreach (var ready in InOrderAsync(search, stage, firstPages, votedAtStage, voted))
                {
                    for (var i = 0; i < ready.Count && !truncated; i++)
                    {
                        // Keep the next few records on their way while this one is read.
                        foreach (var ahead in ready.Skip(i).Take(Concurrency))
                        {
                            ahead.StartDetail(search);
                        }
                        var candidate = ready[i];
                        if (!seen.Add(candidate.Ref)
                            || Assemble(candidate, await candidate.DetailAsync(search), from, to, search.StageLabels)
                                is not { } bill
                            || (withTextOnly && !bill.Text.InRecord))
                        {
                            continue;
                        }
                        if (chosen.Count == limit)
                        {
                            truncated = true; // One more qualifies: the list was cut short.
                            break;
                        }
                        chosen.Add((candidate, bill));
                    }
                    if (truncated)
                    {
                        break;
                    }
                }
                if (truncated)
                {
                    break;
                }
            }

            var bills = await Task.WhenAll(chosen.Select(async c =>
                c.Bill with { Coverage = await CoverageAsync(search, c.Candidate) }));
            return new BillsThatMovedResult(new Window(from, to), bills, truncated);
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    /// <summary>Bills with a roll call in the window, by ref.</summary>
    private static Dictionary<string, Candidate> VotedOn(VoteLedger ledger, DateOnly from, DateOnly to)
    {
        var voted = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (var day in ledger.Days.Where(d => d.Date >= from && d.Date <= to))
        {
            foreach (var subject in day.Subjects)
            {
                if (subject.BillExternalId is not { } billRef)
                {
                    continue; // A nomination, not a bill.
                }
                if (!voted.TryGetValue(billRef, out var candidate))
                {
                    voted[billRef] = candidate = new Candidate(billRef);
                }
                candidate.Cite ??= subject.Cite;
                foreach (var vote in subject.Votes)
                {
                    candidate.Votes.Add((day.Date, vote));
                }
                candidate.Saw(day.Date);
            }
        }
        return voted;
    }

    /// <summary>
    /// One stage's bills, most recent movement first, in groups as soon as
    /// their order is certain: the list arrives a page at a time, and a bill
    /// voted on can fall between any two of its bills.
    /// </summary>
    private async IAsyncEnumerable<List<Candidate>> InOrderAsync(
        Search search, string? stage, IReadOnlyDictionary<string, Task<LegislationPage>> firstPages,
        List<Candidate> votedAtStage, IReadOnlyDictionary<string, Candidate> voted)
    {
        var pending = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (var candidate in votedAtStage)
        {
            pending[candidate.Ref] = candidate;
        }

        if (stage is not null)
        {
            for (var page = 0; page < MaxListPagesPerStage; page++)
            {
                var result = page == 0 && firstPages.TryGetValue(stage, out var first)
                    ? await first
                    : await search.Call(ct => api.GetLegislationAsync(stage, page * ListPageSize, ListPageSize, ct));
                foreach (var band in result.StageBand ?? [])
                {
                    search.StageLabels.TryAdd(band.Key, band.Label);
                }

                var reachedWindowStart = false;
                foreach (var item in result.Items)
                {
                    if (item.LatestActionDate is not { } date || date < search.From)
                    {
                        reachedWindowStart = true;
                        break;
                    }
                    if (!pending.TryGetValue(item.BillExternalId, out var candidate))
                    {
                        candidate = voted.GetValueOrDefault(item.BillExternalId) ?? new Candidate(item.BillExternalId);
                        pending[item.BillExternalId] = candidate;
                    }
                    candidate.Listed(item);
                }
                if (reachedWindowStart || result.Items.Count < ListPageSize)
                {
                    break;
                }

                // Bills that last moved after this page's last date can't be
                // preceded by anything on a later page.
                var through = result.Items[^1].LatestActionDate!.Value;
                var ready = Ordered(pending.Values.Where(c => c.LastMoved > through));
                foreach (var candidate in ready)
                {
                    pending.Remove(candidate.Ref);
                }
                if (ready.Count > 0)
                {
                    yield return ready;
                }
            }
        }

        if (pending.Count > 0)
        {
            yield return Ordered(pending.Values);
        }
    }

    private static List<Candidate> Ordered(IEnumerable<Candidate> candidates) =>
        [.. candidates.OrderByDescending(c => c.LastMoved).ThenBy(c => c.Ref, StringComparer.Ordinal)];

    private static string? KnownStage(string? stageKey) =>
        stageKey is not null && StageOrder.Contains(stageKey) ? stageKey : null;

    /// <summary>
    /// Published stories that cite the bill or any of its roll calls, newest
    /// first: what we've already written.
    /// </summary>
    private async Task<IReadOnlyList<CoveringStory>> CoverageAsync(Search search, Candidate candidate)
    {
        var detail = await candidate.DetailAsync(search);
        var rollCalls = (detail?.Timeline ?? [])
            .Select(t => t.Vote?.VoteExternalId)
            .OfType<string>()
            .Concat(candidate.Votes.Select(v => v.Vote.VoteExternalId))
            .Distinct(StringComparer.Ordinal);
        var pages = await Task.WhenAll(rollCalls
            .Select(vote => search.Call(ct => api.GetVoteCitingPostsAsync(vote, ct)))
            .Prepend(search.Call(ct => api.GetBillCitingPostsAsync(candidate.Ref, ct))));
        return pages
            .SelectMany(page => page.Items)
            .DistinctBy(post => post.Slug)
            .OrderByDescending(post => post.PublishedAt)
            .Select(post => new CoveringStory(
                post.Title ?? post.Slug,
                post.PublishedAt is { } published ? DateOnly.FromDateTime(published.UtcDateTime) : null,
                new Uri(site, $"stories/{Uri.EscapeDataString(post.Slug)}").ToString()))
            .ToList();
    }

    /// <summary>
    /// Congress dates its actions in Washington's time, so "today" is
    /// Washington's today. Where the zone isn't known, Eastern Standard Time is
    /// close enough: an hour off for part of the year.
    /// </summary>
    private DateOnly TodayInWashington()
    {
        var now = time.GetUtcNow();
        var eastern = TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone)
            ? TimeZoneInfo.ConvertTime(now, zone)
            : now.ToOffset(TimeSpan.FromHours(-5));
        return DateOnly.FromDateTime(eastern.DateTime);
    }

    /// <summary>The bill as the tool returns it, without coverage; null when the record has no page for it.</summary>
    private MovedBill? Assemble(
        Candidate candidate, BillDetail? detail, DateOnly from, DateOnly to,
        IReadOnlyDictionary<string, string> stageLabels)
    {
        if (detail is null)
        {
            return null;
        }

        var timeline = detail.Timeline ?? [];
        var timelineVotes = timeline
            .Select(t => t.Vote?.VoteExternalId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var moved = new List<Movement>();
        foreach (var entry in timeline)
        {
            if (entry.Kind == "action" && entry.Date >= from && entry.Date <= to && entry.Action?.Text is { } text)
            {
                moved.Add(new Movement(entry.Date, entry.Action.Chamber, text, entry.Vote?.VoteExternalId));
            }
        }

        // The bill's stage and actions come from Congress.gov, which posts a vote
        // hours after the chamber does: a vote the bill's record doesn't have
        // yet means its stage may be behind.
        var newerVotes = candidate.Votes.Where(v => !timelineVotes.Contains(v.Vote.VoteExternalId)).ToList();
        foreach (var (date, vote) in newerVotes)
        {
            moved.Add(new Movement(date, vote.Chamber, VoteText(vote), vote.VoteExternalId));
        }
        var stageMayBeBehind = newerVotes.Any(v => detail.LatestActionDate is not { } latest || v.Date > latest);

        var stageKey = detail.StageKey ?? candidate.StageKey ?? "unknown";
        var billText = detail.Documents?.Where(d => d.Group == "bill-text").ToList() ?? [];
        var latestText = billText.FirstOrDefault(d => d.IsLatest)
            ?? billText.OrderByDescending(d => d.Date).FirstOrDefault();

        return new MovedBill(
            new BillRef(
                Jurisdiction,
                candidate.Ref,
                candidate.Cite ?? candidate.Ref,
                detail.Title ?? candidate.Title,
                new Uri(site, $"the-record/legislation/{Uri.EscapeDataString(candidate.Ref)}").ToString()),
            new Stage(stageKey, stageLabels.GetValueOrDefault(stageKey, stageKey)),
            detail.LatestActionDate is { } actionDate && detail.LatestActionText is { } actionText
                ? new LatestAction(actionDate, actionText)
                : null,
            [.. moved.OrderByDescending(m => m.Date)],
            stageMayBeBehind,
            new BillText(
                billText.Count > 0,
                latestText is null ? null
                    : latestText.Date is { } textDate ? $"{latestText.Title} ({textDate:yyyy-MM-dd})"
                    : latestText.Title),
            Coverage: []);
    }

    /// <summary>"On Passage: Passed 237–180", adding the count where the result doesn't give it.</summary>
    private static string VoteText(LedgerVote vote)
    {
        var result = vote.Result ?? "Result not recorded";
        if (!result.Contains('(') && vote.Yea is { } yea && vote.Nay is { } nay)
        {
            result = $"{result} {yea}–{nay}";
        }
        return vote.Question is { } question ? $"{question}: {result}" : result;
    }

    /// <summary>One call to the tool: its window, and the API calls it has in flight.</summary>
    private sealed class Search(IRecordApi api, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        private readonly SemaphoreSlim slots = new(Concurrency);

        public IRecordApi Api { get; } = api;
        public DateOnly From { get; } = from;
        public DateOnly To { get; } = to;
        public Dictionary<string, string> StageLabels { get; } = new(StringComparer.Ordinal);

        public async Task<T> Call<T>(Func<CancellationToken, Task<T>> call)
        {
            await slots.WaitAsync(cancellationToken);
            try
            {
                return await call(cancellationToken);
            }
            finally
            {
                slots.Release();
            }
        }
    }

    private sealed class Candidate(string billRef)
    {
        private Task<BillDetail?>? detail;

        public string Ref { get; } = billRef;
        public string? Cite { get; set; }
        public string? Title { get; private set; }
        public string? StageKey { get; private set; }
        public DateOnly? LastMoved { get; private set; }
        public List<(DateOnly Date, LedgerVote Vote)> Votes { get; } = [];

        public void Saw(DateOnly date)
        {
            if (LastMoved is null || date > LastMoved)
            {
                LastMoved = date;
            }
        }

        public void Listed(LegislationItem item)
        {
            Cite = item.DisplayId ?? Cite;
            Title = item.Title;
            StageKey = item.StageKey;
            if (item.LatestActionDate is { } date)
            {
                Saw(date);
            }
        }

        public void StartDetail(Search search) =>
            detail ??= search.Call(ct => search.Api.GetBillAsync(Ref, ct));

        public Task<BillDetail?> DetailAsync(Search search)
        {
            StartDetail(search);
            return detail!;
        }
    }
}

public sealed record BillsThatMovedResult(Window Window, IReadOnlyList<MovedBill> Bills, bool Truncated);

public sealed record Window(DateOnly From, DateOnly To);

public sealed record MovedBill(
    BillRef Bill,
    Stage Stage,
    LatestAction? LatestAction,
    IReadOnlyList<Movement> Moved,
    bool StageMayBeBehind,
    BillText Text,
    IReadOnlyList<CoveringStory> Coverage);

/// <summary>A bill, identified as the Newsroom takes it: jurisdiction and ref.</summary>
public sealed record BillRef(string Jurisdiction, string Ref, string Cite, string? Title, string Url);

public sealed record Stage(string Key, string Label);

public sealed record LatestAction(DateOnly Date, string Text);

/// <summary>Something that happened to the bill; Vote is the roll call's id when it was a vote.</summary>
public sealed record Movement(DateOnly Date, string? Chamber, string Text, string? Vote);

public sealed record BillText(bool InRecord, string? Latest);

public sealed record CoveringStory(string Title, DateOnly? Date, string Url);
