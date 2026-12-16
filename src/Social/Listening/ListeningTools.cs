using System.ComponentModel;
using System.Data.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Social.Mcp;
using Social.Posting;

namespace Social.Listening;

/// <summary>The state of listening. This reads, and changes nothing.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read)]
public sealed class ListeningReadTools(
    IListeningStore store, ListeningStatus status, Tallies tallies, Scorer scorer, IOptions<ListeningOptions> options, TimeProvider time)
{
    [McpServerTool(
        Name = "listening_status", Title = "Whether listening is working",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Whether the service is listening to Bluesky: whether it is reading Bluesky's stream and how far behind " +
        "it is, when the archive of posts was last written, how many accounts it holds a tally for, how many posts " +
        "it has sent to be scored since it started and why (their author posts like a publisher, draws attention, " +
        "or the post was drawn at random), and what the scoring has done with them. Then each channel: its name, " +
        "the sentences that say what belongs in it and what doesn't, how many posts are in it and how many just " +
        "missed it, how many posts people have marked, and how often the scoring agrees with those marks. A " +
        "channel is the discourse on one topic, read from all of Bluesky; people read and correct the channels on " +
        "the Social Desk.")]
    public Task<ListeningStatusResult> StatusAsync(CancellationToken cancellationToken = default) =>
        ListeningTools.Call(async () =>
        {
            var now = time.GetUtcNow();
            double? behind = status.LastEventUs > 0
                ? Math.Max(0, Math.Round((now - DateTimeOffset.FromUnixTimeMilliseconds(status.LastEventUs / 1000)).TotalSeconds))
                : null;
            var reader = new ReaderStatus(options.Value.Enabled, status.Connected, status.Host, behind, status.Posts, status.Trouble);
            var archive = new ArchiveStatus(
                options.Value.ArchiveContainer is not null, status.Files, status.FileBytes, status.LastFile,
                status.LastFileUs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(status.LastFileUs / 1000) : null);
            var sent = status.Sent;
            var counts = scorer.Counts;
            var gate = new GateStatus(
                tallies.Count, tallies.SinceUs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(tallies.SinceUs / 1000) : null,
                sent.Publisher, sent.Attention, sent.Draw);
            var scoring = new ScoringStatus(scorer.Ready, counts.Scored, counts.Kept, counts.Waiting, counts.PassedOver);
            var channels = new List<ChannelStatus>();
            if (scorer.Ready)
            {
                // Read here as well as by the worker, so a mark just made is counted.
                await scorer.RefreshAsync(cancellationToken);
                foreach (var channel in scorer.Channels.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    channels.Add(await ListeningTools.StatusAsync(channel, scorer, store, cancellationToken));
                }
            }
            return new ListeningStatusResult(
                reader, archive, gate, scoring, channels,
                reader switch
                {
                    { Enabled: false } => "Reading the stream is switched off in this copy of the service.",
                    { Connected: false } => "The service isn't connected to Bluesky's stream right now. It reconnects on its own; if this lasts, tell the person you're working with.",
                    _ when !scoring.Ready => "The stream is being read and the tallies kept. This copy of the service has no embedding model, so no post is scored.",
                    _ when scoring.PassedOver > 0 =>
                        "The stream is being read, and posts are being scored for the channels, but more were sent than the " +
                        "service could score: passedOver counts the ones it let go by. Tell the person you're working with.",
                    _ => "The stream is being read, and posts are being scored for the channels.",
                });
        });
}

public static class ListeningTools
{
    internal static async Task<ChannelStatus> StatusAsync(Channel channel, Scorer scorer, IListeningStore store, CancellationToken cancellationToken)
    {
        var counts = await store.CountsAsync(channel.Key, channel.Bar(scorer.Margin), cancellationToken);
        var agreement = scorer.Agreement(channel);
        return new ChannelStatus(
            channel.Key, channel.Name, [.. channel.Belongs.Select(l => l.Text)], [.. channel.DoesNotBelong.Select(l => l.Text)],
            Math.Round(channel.Line, 3), Math.Round(channel.MinCloseness, 3), counts.In.All, counts.Outside.All,
            new AgreementView(agreement.MarkedLess, agreement.LessLeftOut, agreement.MarkedMore, agreement.MoreKept),
            scorer.Rescoring(channel.Key));
    }

    /// <summary>Where a person opens a post, from its address on the network.</summary>
    internal static string PostUrl(string postUri) =>
        postUri.Split('/') is [_, _, var did, _, var key] ? $"https://bsky.app/profile/{did}/post/{key}" : postUri;

    internal static IReadOnlyList<string> Lines(string[]? given, string name)
    {
        var lines = (given ?? []).Select(l => l?.Trim() ?? "").Where(l => l.Length > 0).Distinct().ToList();
        if (lines.Count is 0 or > 12)
        {
            throw new CheckProblem($"{name} takes 1 to 12 sentences.");
        }
        if (lines.Any(l => l.Length > 300))
        {
            throw new CheckProblem($"Each sentence in {name} is up to 300 characters.");
        }
        return lines;
    }

    internal static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (CheckProblem problem)
        {
            throw new McpException(problem.Message);
        }
        catch (Exception e) when (e is DbException or Azure.Identity.AuthenticationFailedException or TimeoutException)
        {
            throw new McpException("The service's database didn't answer, so nothing was read or changed. Try again in a minute.");
        }
    }
}

/// <param name="SecondsBehind">How old the last event read is. Null until one has been read.</param>
/// <param name="Posts">Posts read since the service started.</param>
/// <param name="Trouble">The kind of fault that last stopped the reader, if it hasn't read since.</param>
public sealed record ReaderStatus(bool Enabled, bool Connected, string? Host, double? SecondsBehind, long Posts, string? Trouble);

/// <param name="Files">Files written since the service started, and their size.</param>
/// <param name="Through">The time of the last post in storage.</param>
public sealed record ArchiveStatus(bool Kept, long Files, long Bytes, string? LastFile, DateTimeOffset? Through);

/// <summary>Whose posts are scored. The three counts are posts sent to be scored since the service started.</summary>
/// <param name="Accounts">Accounts the service holds a tally for.</param>
/// <param name="CountingSince">When the tallies began. They take a few days to fill.</param>
/// <param name="FromPublishers">Posts by accounts that post like a publisher.</param>
/// <param name="FromAttention">Posts by accounts whose posts draw replies, quotes and reposts from many others.</param>
/// <param name="FromTheDraw">Posts drawn at random from everyone else.</param>
public sealed record GateStatus(int Accounts, DateTimeOffset? CountingSince, long FromPublishers, long FromAttention, long FromTheDraw);

/// <summary>What the scoring has done since the service started.</summary>
/// <param name="Ready">Whether this copy of the service has the embedding model. Without it nothing is scored.</param>
/// <param name="Scored">Posts scored.</param>
/// <param name="Kept">Of those, the ones in a channel or just outside one. The rest were nowhere near any channel, and nothing of them is kept.</param>
/// <param name="Waiting">Posts sent and not scored yet.</param>
/// <param name="PassedOver">Posts let go by because too many were waiting.</param>
public sealed record ScoringStatus(bool Ready, long Scored, long Kept, int Waiting, long PassedOver);

/// <summary>
/// How the scoring does on the posts people have marked, each scored as if its
/// own mark hadn't been made.
/// </summary>
/// <param name="MarkedLess">Posts marked as not belonging.</param>
/// <param name="LessLeftOut">Of those, the ones the scoring would leave out. The closer to markedLess, the better.</param>
/// <param name="MarkedMore">Posts marked as belonging.</param>
/// <param name="MoreKept">Of those, the ones the scoring would put in. The closer to markedMore, the better.</param>
public sealed record AgreementView(int MarkedLess, int LessLeftOut, int MarkedMore, int MoreKept);

/// <param name="Line">A post's score has to be at or over this to be in the channel.</param>
/// <param name="MinCloseness">And its closeness to what belongs has to be at or over this.</param>
/// <param name="Posts">Posts in the channel now.</param>
/// <param name="JustOutside">Posts that just missed it.</param>
/// <param name="Rescoring">Whether its posts are still being scored again after its definition or its marks changed.</param>
public sealed record ChannelStatus(
    string Key, string Name, IReadOnlyList<string> Belongs, IReadOnlyList<string> DoesNotBelong, double Line, double MinCloseness,
    long Posts, long JustOutside, AgreementView Agreement, bool Rescoring);

public sealed record ListeningStatusResult(
    ReaderStatus Reader, ArchiveStatus Archive, GateStatus Gate, ScoringStatus Scoring, IReadOnlyList<ChannelStatus> Channels, string Next);
