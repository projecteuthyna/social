using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Polly;
using Social.Mcp;

namespace Social.Commissioning;

/// <summary>The tools Wren commissions stories with.</summary>
[McpServerToolType]
[Authorize(Roles = McpRoles.Read)]
public sealed class CommissioningTools(BillsThatMoved billsThatMoved)
{
    [McpServerTool(
        Name = "bills_that_moved", Title = "Bills that moved",
        ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Bills in Congress with an action or a roll call in the last few days, closest to becoming law first: " +
        "became law, with the President, resolving differences, on the floor or in committee in the second " +
        "chamber, then on the floor or in committee in the first. Within a stage, the most recent movement first. " +
        "Each bill carries the jurisdiction and ref that the Newsroom's bill-story takes, and each roll call in " +
        "`moved` carries the vote id that floor-vote-story takes. `stageMayBeBehind` is true when a roll call is " +
        "newer than the bill's latest recorded action: roll calls reach the record hours before the bill's stage " +
        "does, so read the roll call. `text.inRecord` says whether the bill's text is in the record; a story needs " +
        "it. `coverage` lists the stories we've already published on the bill or its roll calls. " +
        "Days are Washington's days.")]
    public async Task<BillsThatMovedResult> BillsThatMovedAsync(
        [Description("How many days back to look for movement, counting today. 1 to 31.")]
        int days = BillsThatMoved.DefaultDays,
        [Description("Leave out bills whose text isn't in the record yet. Off shows them, with text.inRecord false.")]
        bool with_text_only = true,
        [Description("The most bills to return, 1 to 100. `truncated` is true when more qualified.")]
        int limit = BillsThatMoved.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await billsThatMoved.FindAsync(days, with_text_only, limit, cancellationToken);
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new McpException(e.Message.Split(" (Parameter")[0]);
        }
        catch (Exception e) when (e is HttpRequestException or ExecutionRejectedException)
        {
            throw new McpException("The record's API didn't answer. Try again in a few minutes.");
        }
    }
}
