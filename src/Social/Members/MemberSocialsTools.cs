using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Polly;
using Social.Mcp;

namespace Social.Members;

/// <summary>What we hold of members' social accounts. This reads, and changes nothing.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read)]
public sealed class MemberSocialsReadTools(IMemberSocialsApi api)
{
    [McpServerTool(
        Name = "member_socials", Title = "Members' social accounts",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "The social accounts we hold for legislators, the list their pages on projecteuthyna.com draw from. Say " +
        "which members: a jurisdiction with members' ids, a name, an account's address (whose account is this?), " +
        "or a jurisdiction alone for everyone in it. Each member comes back with every account held that fits " +
        "the filters; a member named by id or name comes back even when nothing is held, with an empty list. " +
        "An account's canShow says it is OK to display: the site decides whether it does, and shows none for a " +
        "member who has left office. With missing, the answer is instead the sitting members of the jurisdiction " +
        "who have no account that fits the filters, each with the website we hold as a place to start looking. " +
        "sitting counts the jurisdiction's sitting members and total the members this answer covers, so missing " +
        "alone says how complete a jurisdiction is. A long answer comes in pages: pass cursor back for the next.")]
    public Task<MemberSocialsResult> MemberSocialsAsync(
        [Description("us for Congress, else the state's or city's code, such as wa or sea. Needed with members. With missing, leave it out for every jurisdiction.")]
        string? jurisdiction = null,
        [Description("Members' ids, as their page addresses end: the bioguide id for Congress. Up to 100.")]
        string[]? members = null,
        [Description("A member's name or part of it. Every member who fits comes back, in the jurisdiction if one is given.")]
        string? name = null,
        [Description("An account's address, to find the member or members it is held for.")]
        string? address = null,
        [Description("Only accounts on this platform, such as bluesky, threads, x, facebook, instagram or youtube.")]
        string? platform = null,
        [Description("Only accounts of this kind.")]
        MemberSocialKind? kind = null,
        [Description("Only accounts that are OK to display (true) or that aren't (false).")]
        bool? canShow = null,
        [Description("True for the sitting members with no account that fits platform, kind, canShow and address; with none of those, no account at all.")]
        bool missing = false,
        [Description("Members to a page: 50 unless given, 200 at most.")]
        int? limit = null,
        [Description("The cursor from the page before, with the same arguments.")]
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        MemberSocialsTools.Call(async () =>
        {
            var ids = (members ?? []).Select(m => m.Trim()).Where(m => m.Length > 0).Distinct().ToArray();
            var query = new MemberSocialsQuery(
                Given(jurisdiction)?.ToLowerInvariant(), ids.Length == 0 ? null : ids, Given(name), Given(address),
                Given(platform)?.ToLowerInvariant(), kind is { } k ? MemberSocialsTools.Name(k) : null, canShow, missing,
                Given(cursor), limit);
            if (query.Members is not null && query.Code is null)
            {
                throw new McpException("members needs the jurisdiction their ids belong to.");
            }
            if (query.Code is null && query.Name is null && query.Address is null && !missing)
            {
                throw new McpException("Say which members: a jurisdiction, a name or an account's address.");
            }
            if (ids.Length > MemberSocialsApi.MostItems)
            {
                throw new McpException($"members takes up to {MemberSocialsApi.MostItems} ids at a time; {ids.Length} were given.");
            }
            if (missing && (query.Members is not null || query.Name is not null))
            {
                throw new McpException("missing reads a whole jurisdiction, or everyone when none is given: leave out members and name.");
            }
            if (limit is < 1 or > 200)
            {
                throw new McpException("limit must be from 1 to 200.");
            }
            var page = await api.ReadAsync(query, cancellationToken);
            return new MemberSocialsResult(page.Sitting, page.Total, page.Members, page.Next, page switch
            {
                { Next: not null } => "There is more: call again with the same arguments and this cursor.",
                { Members.Count: 0 } when missing => "No sitting member is missing an account that fits.",
                { Members.Count: 0 } when query.Address is not null => "The account isn't held for any member.",
                { Members.Count: 0 } => "Nothing fits. Check the jurisdiction's code and the spelling of the name.",
                _ when missing => "These members hold no account that fits. add_member_social adds what you find for them.",
                _ => "add_member_social adds an account, update_member_social changes one by its id, and remove_member_social deletes one.",
            });
        });

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>The tools that change what we hold of members' social accounts, and so what their pages can show.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.MembersWrite)]
public sealed class MemberSocialsWriteTools(IMemberSocialsApi api)
{
    [McpServerTool(
        Name = "add_member_social", Title = "Add members' social accounts",
        ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Adds social accounts to what we hold for legislators: up to 100 in a call, one is a list of one. A " +
        "member can hold any number of accounts of any kind on any platform. Give each account's own address " +
        "on the platform; the platform and the handle are read from it. An account with canShow true can " +
        "appear on the member's public page at once, so add only an account you have checked is the member's, " +
        "and add one you are unsure of with canShow false and a note saying what is in doubt. Each account " +
        "stands on its own: the result lists every one in the order given as added, held or refused, and a " +
        "refusal doesn't stop the rest. held means we already had that account for that member and nothing was " +
        "changed, so a load that stopped halfway can be run again.")]
    public Task<MemberSocialChanges> AddMemberSocialAsync(
        [Description("The accounts to add, up to 100.")] NewAccount[] accounts,
        CancellationToken cancellationToken = default) =>
        MemberSocialsTools.Call(async () =>
        {
            MemberSocialsTools.Count(accounts, nameof(accounts));
            var sent = accounts.Select(a => new NewMemberSocial(
                (a.Jurisdiction ?? "").Trim().ToLowerInvariant(), (a.Member ?? "").Trim(), (a.Address ?? "").Trim(),
                MemberSocialsTools.Name(a.Kind), a.CanShow, string.IsNullOrWhiteSpace(a.Note) ? null : a.Note.Trim())).ToArray();
            var outcomes = await api.AddAsync(sent, cancellationToken);
            return MemberSocialsTools.Changes(outcomes, sent.Length, (outcome, _) =>
                outcome.Status == MemberSocialOutcome.Held ? NotApplied(outcome) : null);
        });

    [McpServerTool(
        Name = "update_member_social", Title = "Change members' social accounts",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Changes accounts we hold, each named by its id from member_socials: up to 100 in a call. Give only what " +
        "changes: the address, the kind, canShow or the note; anything left out stays as it is. Turning canShow " +
        "off takes the account off the member's public page and keeps it in the list, which is the way to " +
        "remember an account that is wrong or in doubt: say why in the note. Each change stands on its own, and " +
        "the result lists every one in the order given as changed or refused.")]
    public Task<MemberSocialChanges> UpdateMemberSocialAsync(
        [Description("The changes to make, up to 100.")] AccountChange[] changes,
        CancellationToken cancellationToken = default) =>
        MemberSocialsTools.Call(async () =>
        {
            MemberSocialsTools.Count(changes, nameof(changes));
            var sent = changes.Select((c, at) =>
            {
                var change = new MemberSocialChange(
                    (c.Account ?? "").Trim(), string.IsNullOrWhiteSpace(c.Address) ? null : c.Address.Trim(),
                    c.Kind is { } kind ? MemberSocialsTools.Name(kind) : null, c.CanShow, c.Note?.Trim());
                if (change is { Address: null, Kind: null, CanShow: null, Note: null })
                {
                    throw new McpException(
                        $"Change {at + 1} gives nothing to change: give an address, a kind, canShow or a note. Nothing was changed.");
                }
                return change;
            }).ToArray();
            return MemberSocialsTools.Changes(await api.UpdateAsync(sent, cancellationToken), sent.Length);
        });

    [McpServerTool(
        Name = "remove_member_social", Title = "Remove members' social accounts",
        ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Deletes accounts from what we hold, each named by its id from member_socials: up to 100 in a call. Use " +
        "it for an account that should never have been added, such as a duplicate or a mistyped address. A " +
        "removed account leaves nothing behind, so a later search can find it and add it again: for an account " +
        "that isn't the member's, or no longer is, turn canShow off with update_member_social and say why in the " +
        "note instead. Each id stands on its own, and the result lists every one in the order given as removed " +
        "or refused.")]
    public Task<MemberSocialChanges> RemoveMemberSocialAsync(
        [Description("The ids of the accounts to delete, up to 100.")] string[] accounts,
        CancellationToken cancellationToken = default) =>
        MemberSocialsTools.Call(async () =>
        {
            MemberSocialsTools.Count(accounts, nameof(accounts));
            var ids = accounts.Select(a => (a ?? "").Trim()).ToArray();
            return MemberSocialsTools.Changes(await api.RemoveAsync(ids, cancellationToken), ids.Length);
        });

    /// <summary>What was sent for an account we already held and wasn't applied, as the API names it.</summary>
    private static string NotApplied(MemberSocialOutcome outcome)
    {
        var differs = (outcome.NotApplied ?? []).Select(field => (field, outcome.Account) switch
        {
            ("kind", { } held) => $"its kind is {held.Kind}",
            ("canShow", { } held) => $"its canShow is {(held.CanShow ? "true" : "false")}",
            ("note", _) => "its note is the one it had",
            _ => $"its {field} is as it was",
        }).ToArray();
        return differs.Length == 0
            ? "We already held this account for this member, as given."
            : $"We already held this account for this member and it was left as it is: {string.Join(", ", differs)}. " +
              "update_member_social changes it.";
    }
}

/// <summary>What the member tools share: how they count, report and put a refusal in words.</summary>
public static class MemberSocialsTools
{
    public static string Name(MemberSocialKind kind) => kind switch
    {
        MemberSocialKind.Official => "official",
        MemberSocialKind.Campaign => "campaign",
        _ => "personal",
    };

    public static void Count<T>(T[]? items, string name)
    {
        if (items is null || items.Length == 0)
        {
            throw new McpException($"{name} is empty: give at least one.");
        }
        if (items.Length > MemberSocialsApi.MostItems)
        {
            throw new McpException(
                $"{name} takes up to {MemberSocialsApi.MostItems} at a time and {items.Length} were given. " +
                "Nothing was changed: send them in smaller lists.");
        }
    }

    /// <summary>The API's answer for each item, in the order asked, with what to do about the ones refused.</summary>
    public static MemberSocialChanges Changes(
        IReadOnlyList<MemberSocialOutcome> outcomes, int asked, Func<MemberSocialOutcome, int, string?>? say = null)
    {
        if (outcomes.Count != asked)
        {
            throw new McpException(
                $"The site's API answered for {outcomes.Count} items and {asked} were sent, so which were done can't " +
                "be told from its answer. Read the members with member_socials to see what we hold now.");
        }
        var results = outcomes.Select((outcome, at) => new MemberSocialItem(
            at + 1, outcome.Status, outcome.Member, outcome.Account,
            outcome is { Status: MemberSocialOutcome.Refused, Problem: { } problem }
                ? Say(MemberSocialRefusal.From(problem))
                : say?.Invoke(outcome, at))).ToArray();
        var refused = results.Count(r => r.Status == MemberSocialOutcome.Refused);
        return new MemberSocialChanges(results, results.Length - refused, refused, refused switch
        {
            0 => "All done. The members' public pages draw from this list.",
            _ when refused == results.Length => "Nothing was done: each item says why.",
            _ => "The refused items say why; the rest are done. Put them right and send only those again.",
        });
    }

    /// <summary>A refusal as the tools say it: what happened, what to do, then the API's code.</summary>
    public static string Say(MemberSocialRefusal refusal)
    {
        var advice = refusal.Code switch
        {
            "jurisdiction_unknown" => "The code is us for Congress, else the state's or city's code, such as wa or sea.",
            "member_not_found" => "member_socials with the member's name gives their id.",
            "account_not_found" => "member_socials gives each account's id; it may already have been removed.",
            "not_an_account" => "Give the account's own address on the platform, not a post, a share link or a search.",
            "not_an_address" => "Give the account's whole web address, starting https://.",
            "already_held" =>
                "The member already holds an account at that address: member_socials shows it. Change that one, or remove the duplicate.",
            "kind_unknown" => "The kind is official, campaign or personal.",
            "invalid_request" when refusal.Field is not null => $"The field at fault is {refusal.Field}.",
            _ => null,
        };
        return $"{refusal.Title}{(advice is null ? "" : " " + advice)} [code: {refusal.Code}]";
    }

    /// <summary>Runs a call to the API, and puts a failure in words an agent can act on.</summary>
    public static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (MemberSocialsProblem problem)
        {
            throw new McpException($"{Say(problem.Refusal)} Nothing was changed.");
        }
        catch (MemberSocialsAccessException)
        {
            throw new McpException(
                "The site's API didn't accept the social service's identity. That is a fault in how the service " +
                "is set up, and trying again won't help: tell the person you're working with.");
        }
        catch (MemberSocialsNotThereException)
        {
            throw new McpException(
                "The site's API doesn't have the calls for members' accounts where this service is pointed. " +
                "Trying again won't help: tell the person you're working with.");
        }
        catch (Exception e) when (e is HttpRequestException or ExecutionRejectedException)
        {
            throw new McpException(
                "The site's API didn't answer, so what was done can't be told. Read the members with member_socials " +
                "to see what we hold, then send again what is missing: adding an account twice changes nothing.");
        }
    }
}

/// <summary>Whose account it is: the member's office's, their campaign's, or their own.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MemberSocialKind>))]
public enum MemberSocialKind
{
    [JsonStringEnumMemberName("official")] Official,
    [JsonStringEnumMemberName("campaign")] Campaign,
    [JsonStringEnumMemberName("personal")] Personal,
}

/// <summary>An account to add, as an agent gives it.</summary>
public sealed record NewAccount(
    [property: JsonRequired, Description("us for Congress, else the state's or city's code, such as wa or sea.")]
    string Jurisdiction,
    [property: JsonRequired, Description("The member's id, as their page address ends: the bioguide id for Congress.")]
    string Member,
    [property: JsonRequired, Description("The account's own address on the platform, such as https://bsky.app/profile/example.senate.gov. Not a post or a share link.")]
    string Address,
    [property: JsonRequired, Description("official for the office's account, campaign for the campaign's, personal for the member's own.")]
    MemberSocialKind Kind,
    [property: JsonRequired, Description("True if the account is OK to display on the member's page. There is no default: say which.")]
    bool CanShow,
    [property: Description("Optional, free text: where the account was found, or what is in doubt.")]
    string? Note = null);

/// <summary>A change to an account we hold, as an agent gives it.</summary>
public sealed record AccountChange(
    [property: JsonRequired, Description("The account's id, from member_socials.")]
    string Account,
    [property: Description("Leave out to keep the address.")]
    string? Address = null,
    [property: Description("Leave out to keep the kind.")]
    MemberSocialKind? Kind = null,
    [property: Description("Leave out to keep it. False takes the account off the member's page and keeps it in the list.")]
    bool? CanShow = null,
    [property: Description("Leave out to keep the note. An empty string removes it.")]
    string? Note = null);

public sealed record MemberSocialsResult(
    int? Sitting, int Total, IReadOnlyList<MemberWithSocials> Members, string? Cursor, string Next);

/// <summary>One item of a call: its place in the list given, what became of it, and why when that needs saying.</summary>
public sealed record MemberSocialItem(int Item, string Status, MemberRef? Member, MemberSocial? Account, string? Why);

public sealed record MemberSocialChanges(IReadOnlyList<MemberSocialItem> Results, int Done, int Refused, string Next);
