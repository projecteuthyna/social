using System.Collections.Concurrent;
using Social.Record;

namespace Social.Tests;

/// <summary>A made-up record, served the way the public API serves it.</summary>
public sealed class FakeRecordApi : IRecordApi
{
    public static readonly StageBand[] Stages =
    [
        new("in_committee_origin", "In committee"),
        new("on_floor_origin", "On the floor"),
        new("in_committee_other", "In committee (other chamber)"),
        new("on_floor_other", "On the floor (other chamber)"),
        new("resolving_differences", "Resolving differences"),
        new("with_president", "With the President"),
        new("became_law", "Became law"),
    ];

    public List<VoteDay> VoteDays { get; } = [];
    public Dictionary<string, BillDetail> Bills { get; } = [];
    public Dictionary<string, List<CitingPost>> BillPosts { get; } = [];
    public Dictionary<string, List<CitingPost>> VotePosts { get; } = [];
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Adds a bill with its text in the record, unless told otherwise.</summary>
    public BillDetail AddBill(
        string billRef, string stage, DateOnly latestActionDate, string latestActionText = "Some action.",
        bool withText = true, params TimelineEntry[] timeline)
    {
        var bill = new BillDetail(
            billRef, $"A made-up act ({billRef})", stage, latestActionDate, latestActionText,
            timeline.Length > 0
                ? timeline
                : [new TimelineEntry("action", latestActionDate, new TimelineAction(latestActionText, "House"), null)],
            withText
                ? [new BillDocument("bill-text", "Introduced in House", new DateOnly(2026, 1, 5), false),
                   new BillDocument("bill-text", "Engrossed in House", new DateOnly(2026, 6, 1), true),
                   new BillDocument("summary", "A summary", new DateOnly(2026, 6, 2), true)]
                : [new BillDocument("summary", "A summary", new DateOnly(2026, 6, 2), true)]);
        Bills[billRef] = bill;
        return bill;
    }

    public void AddVote(DateOnly date, string billRef, string cite, LedgerVote vote)
    {
        var day = VoteDays.FirstOrDefault(d => d.Date == date);
        if (day is null)
        {
            day = new VoteDay(date, []);
            VoteDays.Add(day);
        }
        var subjects = day.Subjects.ToList();
        var subject = subjects.FirstOrDefault(s => s.BillExternalId == billRef);
        if (subject is null)
        {
            subjects.Add(new VoteSubject(cite, billRef, $"A made-up act ({billRef})", [vote]));
        }
        else
        {
            subjects[subjects.IndexOf(subject)] = subject with { Votes = [.. subject.Votes, vote] };
        }
        VoteDays[VoteDays.IndexOf(day)] = day with { Subjects = subjects };
    }

    public Task<VoteLedger> GetVotesAsync(int voteDays, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"votes?days={voteDays}");
        return Task.FromResult(new VoteLedger([.. VoteDays.OrderByDescending(d => d.Date).Take(voteDays)]));
    }

    public Task<LegislationPage> GetLegislationAsync(
        string stage, int offset, int limit, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"legislation?stage={stage}&offset={offset}");
        var all = Bills.Values
            .Where(b => b.StageKey == stage)
            .OrderByDescending(b => b.LatestActionDate)
            .ThenBy(b => b.BillExternalId, StringComparer.Ordinal)
            .Select(b => new LegislationItem(
                b.BillExternalId, Cite(b.BillExternalId), b.Title, b.StageKey, b.LatestActionDate, b.LatestActionText))
            .ToList();
        return Task.FromResult(new LegislationPage([.. all.Skip(offset).Take(limit)], all.Count, Stages));
    }

    public Task<BillDetail?> GetBillAsync(string billRef, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"bill/{billRef}");
        return Task.FromResult(Bills.GetValueOrDefault(billRef));
    }

    public Task<CitingPosts> GetBillCitingPostsAsync(string billRef, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"bill/{billRef}/citing-posts");
        var posts = BillPosts.GetValueOrDefault(billRef) ?? [];
        return Task.FromResult(new CitingPosts(posts, posts.Count));
    }

    public Task<CitingPosts> GetVoteCitingPostsAsync(string voteRef, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"vote/{voteRef}/citing-posts");
        var posts = VotePosts.GetValueOrDefault(voteRef) ?? [];
        return Task.FromResult(new CitingPosts(posts, posts.Count));
    }

    /// <summary>"hr-119-9001" as "H.R. 9001".</summary>
    public static string Cite(string billRef)
    {
        var parts = billRef.Split('-');
        return parts[0] switch
        {
            "hr" => $"H.R. {parts[2]}",
            "s" => $"S. {parts[2]}",
            var type => $"{type.ToUpperInvariant()} {parts[2]}",
        };
    }
}

public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
