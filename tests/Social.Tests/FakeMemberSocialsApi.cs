using System.Text.Json.Nodes;
using Social.Members;

namespace Social.Tests;

/// <summary>
/// A stand-in for the site API's member accounts endpoints that behaves as
/// the tools expect of them, over made-up members and accounts.
/// </summary>
public sealed class FakeMemberSocialsApi : IMemberSocialsApi
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<string> Kinds = ["official", "campaign", "personal"];
    private int _ids;

    public sealed record Member(string Code, string Id, string Name, string Chamber, bool Current = true);

    public List<Member> People { get; } =
    [
        new("us", "A000001", "Ada Madeup", "Senate"),
        new("us", "B000002", "Ben Invented", "House"),
        new("us", "C000003", "Cy Former", "House", Current: false),
        new("wa", "101", "Dee Pretend", "House"),
    ];

    public List<(string Code, string MemberId, MemberSocial Account)> Held { get; } = [];
    public List<MemberSocialsQuery> Reads { get; } = [];
    public int PageSize { get; set; } = 100;

    /// <summary>The next call fails with this.</summary>
    public Exception? FailNext { get; set; }

    /// <summary>The next write answers for one item fewer than it was sent.</summary>
    public bool AnswerShort { get; set; }

    public MemberSocial Hold(string code, string memberId, string address, string kind = "official", bool canShow = true, string? note = null)
    {
        var account = new MemberSocial($"acct-{++_ids}", Platform(address), address, Handle(address), kind, canShow, note, Now, Now);
        Held.Add((code, memberId, account));
        return account;
    }

    public Task<MemberSocialsPage> ReadAsync(MemberSocialsQuery query, CancellationToken cancellationToken)
    {
        Fail();
        Reads.Add(query);
        bool Fits(MemberSocial a) =>
            (query.Platform is null || a.Platform == query.Platform)
            && (query.Kind is null || a.Kind == query.Kind)
            && (query.CanShow is null || a.CanShow == query.CanShow)
            && (query.Address is null || a.Address == query.Address);
        var named = query.Members is not null || query.Name is not null;
        var people = People
            .Where(p => query.Code is null || p.Code == query.Code)
            .Where(p => query.Members is null || query.Members.Contains(p.Id))
            .Where(p => query.Name is null || p.Name.Contains(query.Name, StringComparison.OrdinalIgnoreCase))
            .Select(p => new MemberWithSocials(
                p.Code, p.Id, p.Name, p.Chamber, null, $"https://example.test/{p.Id}", p.Current,
                [.. Held.Where(h => h.Code == p.Code && h.MemberId == p.Id && Fits(h.Account)).Select(h => h.Account)]))
            .Where(m => query.Missing ? m.Current && m.Accounts.Count == 0 : named || m.Accounts.Count > 0)
            .ToList();
        var from = query.Cursor is null ? 0 : int.Parse(query.Cursor);
        var page = people.Skip(from).Take(query.Limit ?? PageSize).ToList();
        return Task.FromResult(new MemberSocialsPage(
            query.Code is null ? null : People.Count(p => p.Code == query.Code && p.Current), people.Count, page,
            from + page.Count < people.Count ? (from + page.Count).ToString() : null));
    }

    public Task<IReadOnlyList<MemberSocialOutcome>> AddAsync(IReadOnlyList<NewMemberSocial> accounts, CancellationToken cancellationToken)
    {
        Fail();
        return Answer(accounts.Select(a =>
        {
            if (People.All(p => p.Code != a.Code))
            {
                return Refused("jurisdiction_unknown", "There is no such jurisdiction.");
            }
            if (People.SingleOrDefault(p => p.Code == a.Code && p.Id == a.MemberId) is not { } member)
            {
                return Refused("member_not_found", "There is no such member.");
            }
            if (!Uri.TryCreate(a.Address, UriKind.Absolute, out var uri) || uri.Segments.Length < 2)
            {
                return Refused("not_an_account", "The address is not an account's.");
            }
            if (!Kinds.Contains(a.Kind))
            {
                return Refused("kind_unknown", "There is no such kind.");
            }
            var who = new MemberRef(member.Code, member.Id, member.Name);
            var held = Held.FirstOrDefault(h => h.Code == a.Code && h.MemberId == a.MemberId && h.Account.Address == a.Address);
            string[] differs =
            [
                .. a.Kind != held.Account?.Kind ? ["kind"] : Array.Empty<string>(),
                .. a.CanShow != held.Account?.CanShow ? ["canShow"] : Array.Empty<string>(),
                .. a.Note is not null && a.Note != held.Account?.Note ? ["note"] : Array.Empty<string>(),
            ];
            return held.Account is not null
                ? new MemberSocialOutcome(MemberSocialOutcome.Held, who, held.Account, null, differs)
                : new MemberSocialOutcome(MemberSocialOutcome.Added, who, Hold(a.Code, a.MemberId, a.Address, a.Kind, a.CanShow, a.Note), null);
        }));
    }

    public Task<IReadOnlyList<MemberSocialOutcome>> UpdateAsync(IReadOnlyList<MemberSocialChange> changes, CancellationToken cancellationToken)
    {
        Fail();
        return Answer(changes.Select(c =>
        {
            var at = Held.FindIndex(h => h.Account.Id == c.Id);
            if (at < 0)
            {
                return Refused("account_not_found", "There is no such account.");
            }
            var (code, memberId, account) = Held[at];
            if (c.Address is not null && Held.Any(h => h.Code == code && h.MemberId == memberId && h.Account.Id != c.Id && h.Account.Address == c.Address))
            {
                return Refused("already_held", "The member already has that account.");
            }
            account = account with
            {
                Address = c.Address ?? account.Address,
                Platform = c.Address is null ? account.Platform : Platform(c.Address),
                Handle = c.Address is null ? account.Handle : Handle(c.Address),
                Kind = c.Kind ?? account.Kind,
                CanShow = c.CanShow ?? account.CanShow,
                Note = c.Note switch { null => account.Note, "" => null, var note => note },
            };
            Held[at] = (code, memberId, account);
            return new MemberSocialOutcome(MemberSocialOutcome.Changed, Who(code, memberId), account, null);
        }));
    }

    public Task<IReadOnlyList<MemberSocialOutcome>> RemoveAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        Fail();
        return Answer(ids.Select(id =>
        {
            var at = Held.FindIndex(h => h.Account.Id == id);
            if (at < 0)
            {
                return Refused("account_not_found", "There is no such account.");
            }
            var (code, memberId, account) = Held[at];
            Held.RemoveAt(at);
            return new MemberSocialOutcome(MemberSocialOutcome.Removed, Who(code, memberId), account, null);
        }));
    }

    private Task<IReadOnlyList<MemberSocialOutcome>> Answer(IEnumerable<MemberSocialOutcome> outcomes)
    {
        var all = outcomes.ToList();
        if (AnswerShort)
        {
            AnswerShort = false;
            all.RemoveAt(all.Count - 1);
        }
        return Task.FromResult<IReadOnlyList<MemberSocialOutcome>>(all);
    }

    private MemberRef Who(string code, string memberId) =>
        new(code, memberId, People.Single(p => p.Code == code && p.Id == memberId).Name);

    private static MemberSocialOutcome Refused(string code, string title) =>
        new(MemberSocialOutcome.Refused, null, null, new JsonObject { ["code"] = code, ["title"] = title, ["status"] = 422 });

    private static string Platform(string address) => new Uri(address).Host switch
    {
        "bsky.app" => "bluesky",
        "x.com" => "x",
        "www.threads.com" => "threads",
        var host => host,
    };

    private static string? Handle(string address) =>
        Platform(address) is "bluesky" or "x" or "threads" ? new Uri(address).Segments[^1].TrimStart('@') : null;

    private void Fail()
    {
        if (FailNext is { } failure)
        {
            FailNext = null;
            throw failure;
        }
    }
}
