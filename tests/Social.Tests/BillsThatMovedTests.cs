using Microsoft.Extensions.Options;
using Social.Commissioning;
using Social.Record;
using Xunit;

namespace Social.Tests;

public sealed class BillsThatMovedTests
{
    // Noon in Washington on 2026-12-09.
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);
    private static DateOnly Dec(int day) => new(2026, 12, day);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeRecordApi api = new();

    private BillsThatMoved Service(DateTimeOffset? now = null) =>
        new(api, Options.Create(new RecordOptions { SiteBaseUrl = new Uri("https://example.test/") }),
            new FixedTime(now ?? Now));

    private Task<BillsThatMovedResult> Find(int days = 7, bool withTextOnly = true, int limit = 25) =>
        Service().FindAsync(days, withTextOnly, limit, Ct);

    [Fact]
    public async Task Closest_to_law_comes_first_then_the_most_recent_movement()
    {
        api.AddBill("hr-119-9001", "in_committee_origin", Dec(9));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(4));
        api.AddBill("hr-119-9003", "on_floor_origin", Dec(8));
        api.AddBill("s-119-9004", "with_president", Dec(5));
        api.AddBill("s-119-9005", "became_law", Dec(3));
        api.AddBill("s-119-9006", "resolving_differences", Dec(7));

        var result = await Find();

        Assert.Equal(
            ["s-119-9005", "s-119-9004", "s-119-9006", "hr-119-9003", "hr-119-9002", "hr-119-9001"],
            result.Bills.Select(b => b.Bill.Ref));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task A_bill_identifies_itself_as_the_Newsroom_takes_it()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8), "Placed on the Union Calendar.");

        var bill = Assert.Single((await Find()).Bills);

        Assert.Equal(
            new BillRef("us", "hr-119-9001", "H.R. 9001", "A made-up act (hr-119-9001)",
                "https://example.test/the-record/legislation/hr-119-9001"),
            bill.Bill);
        Assert.Equal(new Stage("on_floor_origin", "On the floor"), bill.Stage);
        Assert.Equal(new LatestAction(Dec(8), "Placed on the Union Calendar."), bill.LatestAction);
        Assert.Equal(new BillText(true, "Engrossed in House (2026-06-01)"), bill.Text);
    }

    [Fact]
    public async Task Bills_that_last_moved_before_the_window_are_left_out()
    {
        api.AddBill("hr-119-9001", "became_law", Dec(2));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(3));

        var result = await Find();

        Assert.Equal(["hr-119-9002"], result.Bills.Select(b => b.Bill.Ref));
        Assert.Equal(new Window(Dec(3), Dec(9)), result.Window);
    }

    [Fact]
    public async Task Moved_lists_the_actions_in_the_window_newest_first_with_their_roll_calls()
    {
        api.AddBill("hr-119-9001", "on_floor_other", Dec(8), "Received in the Senate.", true,
            new TimelineEntry("action", Dec(1), new TimelineAction("Reported by committee.", "House"), null),
            new TimelineEntry("action", Dec(5), new TimelineAction("On passage Passed by recorded vote: 230 - 190", "House"),
                new TimelineVote("house-119-2-501")),
            new TimelineEntry("amendment-action", Dec(5), new TimelineAction("Amendment agreed to.", "House"), null),
            new TimelineEntry("action", Dec(8), new TimelineAction("Received in the Senate.", "Senate"), null));

        var bill = Assert.Single((await Find()).Bills);

        Assert.Equal(
            [
                new Movement(Dec(8), "Senate", "Received in the Senate.", null),
                new Movement(Dec(5), "House", "On passage Passed by recorded vote: 230 - 190", "house-119-2-501"),
            ],
            bill.Moved);
        Assert.False(bill.StageMayBeBehind);
    }

    [Fact]
    public async Task A_roll_call_newer_than_the_bills_record_is_shown_and_flags_the_stage()
    {
        // Passed the House on Dec 8; the bill's own record still reads as of Oct 5.
        api.AddBill("s-119-9001", "in_committee_other", new DateOnly(2026, 10, 5), "Held at the desk.");
        api.AddVote(Dec(8), "s-119-9001", "S. 9001",
            new LedgerVote("house-119-2-777", "House", "On Motion to Suspend the Rules and Pass", "Passed", 379, 23));

        var bill = Assert.Single((await Find()).Bills);

        Assert.Equal("in_committee_other", bill.Stage.Key);
        Assert.True(bill.StageMayBeBehind);
        Assert.Equal(
            [new Movement(Dec(8), "House", "On Motion to Suspend the Rules and Pass: Passed 379–23", "house-119-2-777")],
            bill.Moved);
    }

    [Fact]
    public async Task A_bill_voted_on_sorts_by_its_vote_within_its_stage()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(7));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(4));
        api.AddBill("hr-119-9003", "on_floor_origin", new DateOnly(2026, 11, 20));
        api.AddVote(Dec(6), "hr-119-9003", "H.R. 9003",
            new LedgerVote("house-119-2-600", "House", "On Motion to Recommit", "Failed (200-215)", 200, 215));

        var result = await Find();

        Assert.Equal(["hr-119-9001", "hr-119-9003", "hr-119-9002"], result.Bills.Select(b => b.Bill.Ref));
        Assert.Equal("On Motion to Recommit: Failed (200-215)", result.Bills[1].Moved[0].Text);
    }

    [Fact]
    public async Task Nominations_in_the_votes_are_not_bills()
    {
        api.VoteDays.Add(new VoteDay(Dec(8),
            [new VoteSubject("PN 9", null, "A made-up nomination", [new LedgerVote("senate-119-2-300", "Senate", "On the Nomination", "Confirmed", 51, 49)])]));

        Assert.Empty((await Find()).Bills);
    }

    [Fact]
    public async Task Bills_without_text_are_left_out_unless_asked_for()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(7), withText: false);

        Assert.Equal(["hr-119-9001"], (await Find()).Bills.Select(b => b.Bill.Ref));

        var all = await Find(withTextOnly: false);
        Assert.Equal(["hr-119-9001", "hr-119-9002"], all.Bills.Select(b => b.Bill.Ref));
        Assert.Equal(new BillText(false, null), all.Bills[1].Text);
    }

    [Fact]
    public async Task The_limit_cuts_the_list_and_says_so()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(7));
        api.AddBill("hr-119-9003", "on_floor_origin", Dec(6));

        var cut = await Find(limit: 2);
        Assert.Equal(["hr-119-9001", "hr-119-9002"], cut.Bills.Select(b => b.Bill.Ref));
        Assert.True(cut.Truncated);

        var whole = await Find(limit: 3);
        Assert.Equal(3, whole.Bills.Count);
        Assert.False(whole.Truncated);
    }

    [Fact]
    public async Task A_limit_filled_by_bills_without_text_is_not_truncated()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(7), withText: false);

        var result = await Find(limit: 1);

        Assert.Equal(["hr-119-9001"], result.Bills.Select(b => b.Bill.Ref));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Introduced_and_referred_bills_are_read_only_when_the_list_needs_them()
    {
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8));
        api.AddBill("hr-119-9002", "on_floor_origin", Dec(7));
        api.AddBill("hr-119-9003", "in_committee_origin", Dec(9));

        await Find(limit: 1);
        Assert.DoesNotContain(api.Calls, c => c.Contains("stage=in_committee_origin"));

        var all = await Find(limit: 5);
        Assert.Equal("hr-119-9003", all.Bills[^1].Bill.Ref);
    }

    [Fact]
    public async Task A_stage_longer_than_a_page_stays_in_order()
    {
        // 250 bills referred over the week, and one voted on whose
        // own record is older: it has to land between two pages' bills.
        for (var i = 0; i < 250; i++)
        {
            api.AddBill($"hr-119-{1000 + i}", "in_committee_origin", Dec(9 - i % 7));
        }
        api.AddBill("hr-119-5000", "in_committee_origin", new DateOnly(2026, 11, 1));
        api.AddVote(Dec(8), "hr-119-5000", "H.R. 5000",
            new LedgerVote("house-119-2-650", "House", "On Motion to Discharge", "Failed", 190, 230));

        var result = await Find(limit: 100);

        var moved = result.Bills.Select(b => b.Moved[0].Date).ToList();
        Assert.Equal(moved.OrderByDescending(d => d), moved);
        Assert.True(result.Truncated);
        Assert.Contains(result.Bills, b => b.Bill.Ref == "hr-119-5000");
        Assert.Contains(api.Calls, c => c == "legislation?stage=in_committee_origin&offset=100");
        Assert.DoesNotContain(api.Calls, c => c == "legislation?stage=in_committee_origin&offset=200");
    }

    [Fact]
    public async Task Coverage_lists_stories_on_the_bill_or_its_roll_calls_once_each_newest_first()
    {
        api.AddBill("hr-119-9001", "on_floor_other", Dec(8), "Received in the Senate.", true,
            new TimelineEntry("action", Dec(5), new TimelineAction("Passed House.", "House"), new TimelineVote("house-119-2-501")));
        var older = new CitingPost("story-a", "The House passed a made-up act", new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
        var newer = new CitingPost("story-b", "A made-up act heads to the Senate", new DateTimeOffset(2026, 12, 8, 15, 0, 0, TimeSpan.Zero));
        api.BillPosts["hr-119-9001"] = [newer, older];
        api.VotePosts["house-119-2-501"] = [older];

        var bill = Assert.Single((await Find()).Bills);

        Assert.Equal(
            [
                new CoveringStory("A made-up act heads to the Senate", Dec(8), "https://example.test/stories/story-b"),
                new CoveringStory("The House passed a made-up act", Dec(6), "https://example.test/stories/story-a"),
            ],
            bill.Coverage);
    }

    [Fact]
    public async Task The_window_is_Washingtons_days()
    {
        // 9:30 pm on Dec 8 in Washington is already Dec 9 in UTC.
        var evening = new DateTimeOffset(2026, 12, 9, 2, 30, 0, TimeSpan.Zero);
        api.AddBill("hr-119-9001", "on_floor_origin", Dec(8));

        var result = await Service(evening).FindAsync(1, true, 25, Ct);

        Assert.Equal(new Window(Dec(8), Dec(8)), result.Window);
        Assert.Single(result.Bills);
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(32, 25)]
    [InlineData(7, 0)]
    [InlineData(7, 101)]
    public async Task Days_and_limit_must_be_in_range(int days, int limit)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Find(days, limit: limit));
        Assert.Empty(api.Calls);
    }
}
