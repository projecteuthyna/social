using Npgsql;
using Social.Posting;
using Xunit;

namespace Social.Tests;

/// <summary>
/// The store against a real Postgres, which is where its promises are kept:
/// a change of state that only one caller wins, and a sender's turn that only
/// one connection holds. Runs where SOCIAL_TEST_POSTGRES names a database, as
/// the workflow does; skipped elsewhere.
/// </summary>
public sealed class PostgresOutboxStoreTests : IAsyncLifetime
{
    private static readonly string? Database = Environment.GetEnvironmentVariable("SOCIAL_TEST_POSTGRES");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource? source;
    private PostgresOutboxStore store = null!;

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Database))
        {
            return;
        }
        source = NpgsqlDataSource.Create(Database);
        store = new PostgresOutboxStore(source);
        await store.PrepareAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (source is not null)
        {
            await source.DisposeAsync();
        }
    }

    private static void NeedsPostgres() =>
        Assert.SkipWhen(string.IsNullOrEmpty(Database), "SOCIAL_TEST_POSTGRES names no database.");

    private static PostRequest Request(string state = PostRequest.Waiting, string? fingerprint = null) => new()
    {
        Id = Guid.NewGuid(), Account = "bluesky:projecteuthyna.com", Outreach = true, State = state,
        Fingerprint = fingerprint ?? Guid.NewGuid().ToString("N"),
        Draft = new PostDraft("bluesky:projecteuthyna.com", "A made-up post. 🗳️", null, null, null, null),
        Prepared = new Prepared("A made-up post. 🗳️", null, [], null, null, null, new Dictionary<string, string> { ["rep.example.com"] = "did:plc:rep" }),
        About = new PostAbout(Bill: "hr-119-9001"),
        CreatedAt = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.FromHours(-5)),
        LapsesAt = new DateTimeOffset(2026, 12, 11, 17, 0, 0, TimeSpan.FromHours(-5)),
    };

    [Fact]
    public async Task The_tables_are_made_once_however_often_it_is_asked()
    {
        NeedsPostgres();

        await store.PrepareAsync(Ct);
        await Task.WhenAll(store.PrepareAsync(Ct), store.PrepareAsync(Ct), store.PrepareAsync(Ct));

        await using var command = source!.CreateCommand("select count(*) from social_schema");
        // One row for each change to the schema.
        Assert.Equal(3L, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task A_request_comes_back_as_it_went_in()
    {
        NeedsPostgres();
        var request = Request();

        await store.AddAsync(request, Ct);
        var read = await store.GetAsync(request.Id, Ct);

        Assert.NotNull(read);
        Assert.Equal(request.Prepared.Text, read.Prepared.Text);
        Assert.Equal("did:plc:rep", read.Prepared.Mentions["rep.example.com"]);
        Assert.Equal(request.About, read.About);
        Assert.Equal(request.CreatedAt, read.CreatedAt);
        Assert.Null(await store.GetAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Only_one_of_two_takers_moves_a_request_on()
    {
        NeedsPostgres();
        var request = Request();
        await store.AddAsync(request, Ct);

        var takers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            store.UpdateAsync(request with { State = PostRequest.Sending }, PostRequest.Waiting, Ct)));

        Assert.Single(takers, won => won);
        Assert.Equal(PostRequest.Sending, (await store.GetAsync(request.Id, Ct))!.State);
        Assert.False(await store.UpdateAsync(request with { State = PostRequest.Withdrawn }, PostRequest.Waiting, Ct));
    }

    [Fact]
    public async Task Only_one_connection_has_the_senders_turn()
    {
        NeedsPostgres();

        await using (var first = await store.TakeTurnAsync(Ct))
        {
            Assert.NotNull(first);
            Assert.Null(await store.TakeTurnAsync(Ct));
        }

        await using var next = await store.TakeTurnAsync(Ct);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task The_outbox_sends_from_Postgres_as_it_does_from_memory()
    {
        NeedsPostgres();
        var platform = new FakePlatform();
        var options = new PostingOptions { AnswerWait = TimeSpan.Zero };
        options.Accounts["bluesky"] = new AccountOptions { Platform = "bluesky", Handle = "projecteuthyna.com", Id = "did:plc:us" };
        var outbox = new Outbox(
            store, [platform], new FakeShareImagesApi(), new NoCards(), Microsoft.Extensions.Options.Options.Create(options),
            Microsoft.Extensions.Options.Options.Create(new Social.Commissioning.RecordOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Outbox>.Instance);
        var text = $"A made-up post {Guid.NewGuid():N}.";

        var asked = await outbox.SubmitAsync(new PostDraft("bluesky:projecteuthyna.com", text, null, null, null, null), null, Ct);
        while (await outbox.RunOnceAsync(Ct))
        {
        }

        var sent = await store.GetAsync(asked.Id, Ct);
        Assert.Equal(PostRequest.Sent, sent!.State);
        Assert.Contains(platform.Sent, p => p.Text == text);
        Assert.Contains(await store.ByUrlAsync([sent.Url!], Ct), r => r.Id == asked.Id);
    }

    [Fact]
    public async Task Requests_are_found_by_state_by_what_they_are_and_by_the_post_they_made()
    {
        NeedsPostgres();
        var sentAt = new DateTimeOffset(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);
        var waiting = Request();
        var url = $"https://bsky.app/profile/projecteuthyna.com/post/{Guid.NewGuid():N}";
        var sent = Request(PostRequest.Sent) with { Url = url, DoneAt = sentAt };
        await store.AddAsync(waiting, Ct);
        await store.AddAsync(sent, Ct);

        var open = await store.ListAsync([PostRequest.Waiting, PostRequest.Sending], null, Ct);
        var lately = await store.ListAsync([PostRequest.Sent], sentAt.AddMinutes(-1), Ct);
        var before = await store.ListAsync([PostRequest.Sent], sentAt.AddMinutes(1), Ct);

        Assert.Contains(open, r => r.Id == waiting.Id);
        Assert.DoesNotContain(open, r => r.Id == sent.Id);
        Assert.Contains(lately, r => r.Id == sent.Id);
        Assert.DoesNotContain(before, r => r.Id == sent.Id);
        Assert.Equal(waiting.Id, (await store.RepeatAsync(waiting.Fingerprint, sentAt, Ct))?.Id);
        Assert.Equal(sent.Id, (await store.RepeatAsync(sent.Fingerprint, sentAt.AddMinutes(-10), Ct))?.Id);
        Assert.Null(await store.RepeatAsync(sent.Fingerprint, sentAt.AddMinutes(10), Ct));
        Assert.Equal(sent.Id, Assert.Single(await store.ByUrlAsync([url], Ct)).Id);
    }
}
