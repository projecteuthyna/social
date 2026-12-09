using ModelContextProtocol.Protocol;

namespace Social.Mcp;

/// <summary>How the MCP server introduces itself to the clients and agents that connect.</summary>
public static class ServerIdentity
{
    public const string Name = "euthyna-social";
    public const string Title = "Euthyna Social";
    public const string Description =
        "Project Euthyna's social media platform: read-only tools over the public record, " +
        "starting with the bills to commission stories from.";
    public const string Website = "https://projecteuthyna.com/";
    public const string Icon = "https://projecteuthyna.com/favicon.svg";

    /// <summary>What an agent is told when it connects, before it calls anything.</summary>
    public const string Instructions = """
        Euthyna Social is Project Euthyna's social media platform. Its tools are read-only: they read the
        public record at projecteuthyna.com, return facts with the record pages and stories they come from,
        and change or post nothing.

        Commissioning: bills_that_moved lists the bills in Congress that moved recently, closest to becoming
        law first. To commission a story, use the Euthyna Newsroom's create_work_item. A bill-story takes the
        bill's jurisdiction and ref; a floor-vote-story takes the jurisdiction and the vote id of a roll call
        in moved. The Newsroom refuses a commission while a story on the same bill or vote is still being
        worked, and names that work item.

        A story needs the bill's text in the record (text.inRecord). Where stageMayBeBehind is true, a roll
        call is newer than the bill's recorded stage: read the roll call. coverage lists what we've already
        published on the bill or its roll calls.
        """;

    public static Implementation Implementation(string version) => new()
    {
        Name = Name,
        Title = Title,
        Version = version,
        Description = Description,
        WebsiteUrl = Website,
        Icons = [new Icon { Source = Icon, MimeType = "image/svg+xml", Sizes = ["any"] }],
    };
}
