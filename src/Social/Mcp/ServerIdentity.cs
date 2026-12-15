using ModelContextProtocol.Protocol;

namespace Social.Mcp;

/// <summary>How the MCP server introduces itself to the clients and agents that connect.</summary>
public static class ServerIdentity
{
    public const string Name = "euthyna-social";
    public const string Title = "Euthyna Social";
    public const string Description =
        "Project Euthyna's social media platform: the bills to commission stories from, " +
        "the images that go out with a story or a post, posting to our social accounts, the Euthyna Feed, " +
        "and the social accounts we hold for legislators.";
    public const string Website = "https://projecteuthyna.com/";
    public const string Icon = "https://projecteuthyna.com/favicon.svg";

    /// <summary>What an agent is told when it connects, before it calls anything.</summary>
    public const string Instructions = """
        Euthyna Social is Project Euthyna's social media platform. Its tools read the public record at
        projecteuthyna.com and return facts with the record pages and stories they come from, and they make
        the images that go out with a story or a post, and they post to our social accounts. You see the
        tools your roles cover.

        When you start work, call our_outbox: a post asked for earlier can fail after the conversation that
        asked for it has ended, and you are the one who will see it. Tell the person you're working with
        about anything it lists as stopped.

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

        Posting: you ask for a post and the service sends it. our_accounts lists the accounts we post from
        and each platform's rules; every post names one account, so the same words on three accounts is
        three calls, and each can be written for its platform. check_post takes what post takes and sends
        nothing: it returns the text as it will appear, its length against the limit, the card its link
        shows, and anything that would stop it. Show the person you're working with what check_post
        returned, and call post with the same arguments once they say yes.

        post answers with a request and its state. A post of our own goes out within seconds and comes back
        sent, with its URL. A reply to, quote of or mention of another account waits its turn, five minutes
        after the last one, and comes back waiting: waiting is not posted, so never say it is. our_outbox
        shows what is waiting and what failed; withdraw takes back a request that hasn't gone out. A reply
        can name a request that is still waiting, which is how a thread is asked for in order. repost, like
        and follow are requests too, for the accounts our_accounts says can do them: a repost or a like goes
        out at once, and a follow waits its turn like a reply. Each is a public act in our name, so ask the
        person you're working with first. our_posts
        reads what we have posted from the accounts themselves. No tool edits or deletes a post.

        Listening: the Euthyna Feed is a Bluesky feed of the posts of the accounts on our follow list. The
        list is kept privately in this service: it is not who our account follows on Bluesky, adding to it
        follows nobody, and nobody on Bluesky can see it. follow_list reads it, and add_to_follow_list and
        remove_from_follow_list change it; change it when the person you're working with asks. feed_status
        says whether the feed is being kept up to date, and counts the signals the Bluesky app reports
        from its viewers: "Show more like this" and "Show less like this", and the posts they saw, opened,
        liked, reposted, replied to, quoted and shared. publish_feed puts a feed's name and description on
        our Bluesky profile, which is public: call it only with words the person you're working with has
        said yes to.

        Scoring: every post on the feed is scored for whether it belongs there, by how close its words are
        to examples of what belongs and of what doesn't. The examples are the feed's topic, plain sentences
        that set_feed_topic sets, and the posts viewers marked: "Show less like this" says a post doesn't
        belong, and "Show more like this", a like, a repost, a reply, a quote or a share says it does.
        An account on the follow list has a kind, which set_account_kind sets: a member of Congress and a
        committee are followed for who they are, so their posts are never left out, and the scoring applies
        to the rest. The posts scored under the line are shown on a second feed, Euthyna Not, which
        publish_feed publishes with feed "not", and scored_posts lists them with the examples each score
        came from. The feed itself leaves those posts out while filtering is on, which feed_status gives
        as scoring.filtering and no tool changes. A viewer's "Show less like this" on the feed and "Show
        more like this" on Euthyna Not correct the scoring's mistakes, and feed_status says how often
        the scoring agrees with the viewers' own marks.

        Members' accounts: we keep a list of legislators' own social accounts, and each member's page on
        projecteuthyna.com draws from it. member_socials reads it, for a member, a name, an account's
        address or a whole jurisdiction, and with missing lists the sitting members we hold nothing for.
        add_member_social, update_member_social and remove_member_social change it, up to 100 accounts in a
        call. A member can hold any number of accounts. The tools check nothing about an account: finding
        it and making sure it is the member's is your work. An account's canShow says it is OK to display
        and the site decides whether it does. Keep an account that is wrong or in doubt in the list with
        canShow off and a note saying why, so the next search doesn't add it again; remove only what should
        never have been added.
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
