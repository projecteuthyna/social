using ModelContextProtocol.Protocol;

namespace Social.Mcp;

/// <summary>How the MCP server introduces itself to the clients and agents that connect.</summary>
public static class ServerIdentity
{
    public const string Name = "euthyna-social";
    public const string Title = "Euthyna Social";
    public const string Description =
        "Project Euthyna's social media platform: the bills to commission stories from, " +
        "and the images that go out with a story or a post.";
    public const string Website = "https://projecteuthyna.com/";
    public const string Icon = "https://projecteuthyna.com/favicon.svg";

    /// <summary>What an agent is told when it connects, before it calls anything.</summary>
    public const string Instructions = """
        Euthyna Social is Project Euthyna's social media platform. Its tools read the public record at
        projecteuthyna.com and return facts with the record pages and stories they come from, and they make
        the images that go out with a story or a post. Nothing here posts to a social account. You see the
        tools your roles cover.

        Commissioning: bills_that_moved lists the bills in Congress that moved recently, closest to becoming
        law first. To commission a story, use the Euthyna Newsroom's create_work_item. A bill-story takes the
        bill's jurisdiction and ref; a floor-vote-story takes the jurisdiction and the vote id of a roll call
        in moved. The Newsroom refuses a commission while a story on the same bill or vote is still being
        worked, and names that work item.

        A story needs the bill's text in the record (text.inRecord). Where stageMayBeBehind is true, a roll
        call is newer than the bill's recorded stage: read the roll call. coverage lists what we've already
        published on the bill or its roll calls.

        Images: make_image makes an image from words you supply (a headline, optionally a deck and a note)
        and, for an illustrated one, a sentence naming what to draw. The site sets the type and draws the
        picture; you never give sizes, layout or style. An illustrated image comes back with status drawing:
        call get_image until it is ready. revise_image changes only what you give it, and redraw_image draws
        the same subject again. Drawings cost money and are capped by the day and by the image, so change the
        words freely and ask for a new picture only when one is wanted.

        A ready image has a version and a previewUrl. Show the person you're working with the previewUrl, and
        the alt text beside it, and revise until they say yes. Every change is a new version with a new
        preview. set_story_card makes an image a story's share card, the picture the story's link shows in a
        feed, and changes the public site: call it only with the version they said yes to. It can be set
        before the story is published, which is better; get_story_card then says whether the published page
        carries the card.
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
