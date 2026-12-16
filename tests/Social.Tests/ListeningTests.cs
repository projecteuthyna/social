using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Social.Listening;
using Xunit;

namespace Social.Tests;

/// <summary>Made-up events in the shape Jetstream sends them.</summary>
public static class Events
{
    public const string Rep = "did:plc:rep";
    public const string Reporter = "did:plc:reporter";
    public const string Stranger = "did:plc:stranger";

    /// <param name="langs">The post's language tags. Null for a post with none.</param>
    public static byte[] Post(string did, string rkey, long us, string? replyTo = null, string[]? langs = null)
    {
        var record = new JsonObject
        {
            ["$type"] = "app.bsky.feed.post",
            ["createdAt"] = "2026-12-12T15:00:00.000Z",
            ["text"] = "A made-up post.",
        };
        if (langs is not null)
        {
            record["langs"] = new JsonArray([.. langs.Select(l => (JsonNode)l)]);
        }
        if (replyTo is not null)
        {
            record["reply"] = new JsonObject
            {
                ["parent"] = new JsonObject { ["cid"] = "c", ["uri"] = replyTo },
                ["root"] = new JsonObject { ["cid"] = "c", ["uri"] = replyTo },
            };
        }
        return Commit(did, us, StreamEvent.Create, StreamEvent.Post, rkey, record);
    }

    public static byte[] Repost(string did, string rkey, long us, string of) =>
        Commit(did, us, StreamEvent.Create, StreamEvent.Repost, rkey, new JsonObject
        {
            ["$type"] = "app.bsky.feed.repost",
            ["createdAt"] = "2026-12-12T15:00:00.000Z",
            ["subject"] = new JsonObject { ["cid"] = "c", ["uri"] = of },
        });

    public static byte[] Delete(string did, string collection, string rkey, long us) =>
        Commit(did, us, StreamEvent.Delete, collection, rkey, null);

    private static byte[] Commit(string did, long us, string operation, string collection, string rkey, JsonObject? record)
    {
        var commit = new JsonObject { ["rev"] = "r", ["operation"] = operation, ["collection"] = collection, ["rkey"] = rkey };
        if (record is not null)
        {
            commit["record"] = record;
            commit["cid"] = "c";
        }
        return Encoding.UTF8.GetBytes(
            new JsonObject { ["did"] = did, ["time_us"] = us, ["kind"] = "commit", ["commit"] = commit }.ToJsonString());
    }

    public static string PostUri(string did, string rkey) => $"at://{did}/app.bsky.feed.post/{rkey}";

    /// <summary>A time in Jetstream's microseconds.</summary>
    public static long Us(int hour, int minute, int second = 0) =>
        new DateTimeOffset(2026, 12, 12, hour, minute, second, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;
}

/// <summary>Keeps what the archive writes, and can be made to fail.</summary>
public sealed class KeptArchive : IArchiveStore
{
    public Dictionary<string, byte[]> Files { get; } = [];
    public bool Failing { get; set; }

    public Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken)
    {
        if (Failing)
        {
            throw new IOException("Storage is down.");
        }
        Files[name] = gzip.ToArray();
        return Task.CompletedTask;
    }

    public string[] Lines(string name)
    {
        using var gzip = new GZipStream(new MemoryStream(Files[name]), CompressionMode.Decompress);
        return new StreamReader(gzip).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}

public sealed class MovingTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class StreamEventTests
{
    [Fact]
    public void Reads_a_post_a_reply_and_a_repost()
    {
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p1", 10), out var post));
        Assert.Equal((Events.Rep, 10L, StreamEvent.Post, StreamEvent.Create, null),
            (post.Did, post.TimeUs, post.Collection, post.Operation, post.ReplyParent));
        Assert.Equal(Events.PostUri(Events.Rep, "p1"), post.Uri);

        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p2", 11, Events.PostUri(Events.Stranger, "x")), out var reply));
        Assert.Equal(Events.Stranger, StreamEvent.DidOf(reply.ReplyParent));

        Assert.True(StreamEvent.TryRead(Events.Repost(Events.Rep, "r1", 12, Events.PostUri(Events.Stranger, "x")), out var repost));
        Assert.Equal(Events.PostUri(Events.Stranger, "x"), repost.Subject);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "en" }, true)]
    [InlineData(new[] { "en-US" }, true)]
    [InlineData(new[] { "EN-gb" }, true)]
    [InlineData(new[] { "ja", "en" }, true)]
    [InlineData(new[] { "" }, true)]
    [InlineData(new[] { "ja" }, false)]
    [InlineData(new[] { "es", "pt-BR" }, false)]
    [InlineData(new[] { "eo" }, false)]
    [InlineData(new[] { "enm" }, false)]
    public void A_post_is_for_the_archive_when_it_is_tagged_English_or_has_no_language_tag(string[]? langs, bool forArchive)
    {
        Assert.True(StreamEvent.TryRead(Events.Post(Events.Rep, "p1", 10, langs: langs), out var post));
        Assert.Equal(forArchive, post.ForArchive);
    }

    [Fact]
    public void A_repost_is_never_for_the_archive()
    {
        Assert.True(StreamEvent.TryRead(Events.Repost(Events.Rep, "r1", 12, Events.PostUri(Events.Stranger, "x")), out var repost));
        Assert.False(repost.ForArchive);
    }

    [Theory]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"identity","identity":{}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.like","rkey":"k","record":{}}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"update","collection":"app.bsky.feed.post","rkey":"k","record":{}}}""")]
    [InlineData("""{"did":"did:plc:a","time_us":1,"kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.repost","rkey":"k","record":{"subject":{"uri":"https://example.com"}}}}""")]
    [InlineData("""{"did":"did:plc:a","kind":"commit","commit":{"operation":"create","collection":"app.bsky.feed.post","rkey":"k","record":{}}}""")]
    [InlineData("not json")]
    public void Passes_over_what_it_doesnt_act_on(string json) =>
        Assert.False(StreamEvent.TryRead(Encoding.UTF8.GetBytes(json), out _));
}

public sealed class ArchiveWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly KeptArchive kept = new();
    private readonly MovingTime time = new(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));

    private ArchiveWriter Writer(Action<ListeningOptions>? change = null)
    {
        var options = new ListeningOptions();
        change?.Invoke(options);
        return new ArchiveWriter(kept, Options.Create(options), time);
    }

    [Fact]
    public async Task A_file_is_the_posts_as_they_came_one_to_a_line_named_for_its_hour_and_first_post()
    {
        var writer = Writer();
        var first = Events.Post(Events.Rep, "p1", Events.Us(15, 4));
        var second = Events.Post(Events.Stranger, "p2", Events.Us(15, 5));
        writer.Add(first, Events.Us(15, 4));
        writer.Add(second, Events.Us(15, 5));
        writer.Close();

        var file = Assert.Single(await writer.WriteClosedAsync(Ct));

        Assert.Equal($"posts/2026/12/12/15/{Events.Us(15, 4)}.jsonl.gz", file.Name);
        Assert.Equal((2, Events.Us(15, 5)), (file.Posts, file.ThroughUs));
        Assert.Equal([Encoding.UTF8.GetString(first), Encoding.UTF8.GetString(second)], kept.Lines(file.Name));
    }

    [Fact]
    public async Task A_post_from_the_next_hour_starts_a_new_file()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 59)), Events.Us(15, 59));
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(16, 0)), Events.Us(16, 0));
        writer.Close();

        var files = await writer.WriteClosedAsync(Ct);

        Assert.Equal(
            [$"posts/2026/12/12/15/{Events.Us(15, 59)}.jsonl.gz", $"posts/2026/12/12/16/{Events.Us(16, 0)}.jsonl.gz"],
            files.Select(f => f.Name));
    }

    [Fact]
    public async Task A_file_closes_when_it_is_old_enough_or_full()
    {
        var writer = Writer(o => o.ArchiveFileBytes = 500);
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.CloseIfDue();
        Assert.False(writer.HasClosedFiles);

        time.Now += TimeSpan.FromMinutes(5);
        writer.CloseIfDue();
        Assert.True(writer.HasClosedFiles);

        // Two posts are past 500 bytes, so the third finds the file full.
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(15, 2)), Events.Us(15, 2));
        writer.Add(Events.Post(Events.Rep, "p3", Events.Us(15, 3)), Events.Us(15, 3));
        writer.Add(Events.Post(Events.Rep, "p4", Events.Us(15, 4)), Events.Us(15, 4));
        writer.Close();

        Assert.Equal([1, 2, 1], (await writer.WriteClosedAsync(Ct)).Select(f => f.Posts));
    }

    [Fact]
    public async Task A_file_storage_refuses_is_kept_and_tried_again()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.Close();
        kept.Failing = true;

        await Assert.ThrowsAsync<IOException>(() => writer.WriteClosedAsync(Ct));
        Assert.True(writer.HasClosedFiles);

        kept.Failing = false;
        Assert.Single(await writer.WriteClosedAsync(Ct));
        Assert.False(writer.HasClosedFiles);
    }

    [Fact]
    public async Task Discarding_forgets_what_is_held()
    {
        var writer = Writer();
        writer.Add(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Events.Us(15, 1));
        writer.Close();
        writer.Add(Events.Post(Events.Rep, "p2", Events.Us(15, 2)), Events.Us(15, 2));

        writer.Discard();
        writer.Close();

        Assert.Empty(await writer.WriteClosedAsync(Ct));
    }
}

public sealed class ListenerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly InMemoryListeningStore store = new();
    private readonly KeptArchive kept = new();
    private readonly ArchiveWriter writer;
    private readonly Listener listener;

    public ListenerTests()
    {
        writer = new ArchiveWriter(kept, Options.Create(new ListeningOptions()), TimeProvider.System);
        listener = new Listener(store, writer, new ListeningStatus());
    }

    private async Task Follow(params string[] dids)
    {
        await store.FollowAsync([.. dids.Select(d => new Followed(d, d[8..] + ".example.com", null, DateTimeOffset.UtcNow))], Ct);
        await listener.RefreshAsync(Ct, first: true);
    }

    private async Task<string[]> OnFeed() =>
        [.. (await store.PageAsync(100, null, null, Ct)).Select(e => e.PostUri)];

    [Fact]
    public async Task Any_accounts_post_goes_to_the_archive_and_only_followed_accounts_posts_go_on_the_feed()
    {
        await Follow(Events.Rep);

        await listener.HandleAsync(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Ct);
        await listener.HandleAsync(Events.Post(Events.Stranger, "p2", Events.Us(15, 2)), Ct);
        await listener.HandleAsync(Events.Repost(Events.Stranger, "r1", Events.Us(15, 3), Events.PostUri(Events.Rep, "p1")), Ct);
        writer.Close();

        Assert.Equal(2, Assert.Single(await writer.WriteClosedAsync(Ct)).Posts);
        Assert.Equal([Events.PostUri(Events.Rep, "p1")], await OnFeed());
    }

    [Fact]
    public async Task A_post_tagged_only_with_other_languages_stays_out_of_the_archive_and_still_goes_on_the_feed()
    {
        await Follow(Events.Rep);

        await listener.HandleAsync(Events.Post(Events.Stranger, "english", Events.Us(15, 1), langs: ["en"]), Ct);
        await listener.HandleAsync(Events.Post(Events.Stranger, "untagged", Events.Us(15, 2)), Ct);
        await listener.HandleAsync(Events.Post(Events.Stranger, "japanese", Events.Us(15, 3), langs: ["ja"]), Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "spanish", Events.Us(15, 4), langs: ["es"]), Ct);
        writer.Close();

        Assert.Equal(2, Assert.Single(await writer.WriteClosedAsync(Ct)).Posts);
        Assert.Equal([Events.PostUri(Events.Rep, "spanish")], await OnFeed());
    }

    [Fact]
    public async Task A_reply_goes_on_the_feed_when_it_is_to_the_authors_own_post_or_to_another_followed_account()
    {
        await Follow(Events.Rep, Events.Reporter);

        await listener.HandleAsync(Events.Post(Events.Rep, "thread2", Events.Us(15, 1), Events.PostUri(Events.Rep, "thread1")), Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "toReporter", Events.Us(15, 2), Events.PostUri(Events.Reporter, "x")), Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "toStranger", Events.Us(15, 3), Events.PostUri(Events.Stranger, "x")), Ct);

        Assert.Equal(
            [Events.PostUri(Events.Rep, "toReporter"), Events.PostUri(Events.Rep, "thread2")],
            await OnFeed());
    }

    [Fact]
    public async Task A_repost_by_a_followed_account_puts_the_post_on_the_feed_once_and_undoing_it_takes_it_off()
    {
        await Follow(Events.Rep, Events.Reporter);
        var post = Events.PostUri(Events.Stranger, "x");

        await listener.HandleAsync(Events.Repost(Events.Rep, "r1", Events.Us(15, 1), post), Ct);
        await listener.HandleAsync(Events.Repost(Events.Reporter, "r2", Events.Us(15, 2), post), Ct);

        var entry = Assert.Single(await store.PageAsync(100, null, null, Ct));
        Assert.Equal((post, Events.Rep, $"at://{Events.Rep}/app.bsky.feed.repost/r1"), (entry.PostUri, entry.ActorDid, entry.RepostUri));

        await listener.HandleAsync(Events.Delete(Events.Rep, StreamEvent.Repost, "r1", Events.Us(15, 3)), Ct);
        Assert.Empty(await OnFeed());
    }

    [Fact]
    public async Task A_deleted_post_comes_off_the_feed_whoever_wrote_it()
    {
        await Follow(Events.Rep);
        await listener.HandleAsync(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Ct);
        await listener.HandleAsync(Events.Repost(Events.Rep, "r1", Events.Us(15, 2), Events.PostUri(Events.Stranger, "x")), Ct);

        await listener.HandleAsync(Events.Delete(Events.Stranger, StreamEvent.Post, "x", Events.Us(15, 3)), Ct);
        Assert.Equal([Events.PostUri(Events.Rep, "p1")], await OnFeed());

        await listener.HandleAsync(Events.Delete(Events.Rep, StreamEvent.Post, "p1", Events.Us(15, 4)), Ct);
        Assert.Empty(await OnFeed());
    }

    [Fact]
    public async Task Posts_the_stream_repeats_after_a_restart_arent_archived_twice_and_stay_once_on_the_feed()
    {
        await Follow(Events.Rep);
        listener.ArchivedThroughUs = Events.Us(15, 2);

        await listener.HandleAsync(Events.Post(Events.Rep, "old", Events.Us(15, 2)), Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "old", Events.Us(15, 2)), Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "new", Events.Us(15, 3)), Ct);
        writer.Close();

        Assert.Equal(1, Assert.Single(await writer.WriteClosedAsync(Ct)).Posts);
        Assert.Equal([Events.PostUri(Events.Rep, "new"), Events.PostUri(Events.Rep, "old")], await OnFeed());
    }

    [Fact]
    public async Task Taking_an_account_off_the_list_takes_its_posts_off_the_feed()
    {
        await Follow(Events.Rep, Events.Reporter);
        await listener.HandleAsync(Events.Post(Events.Rep, "p1", Events.Us(15, 1)), Ct);
        await listener.HandleAsync(Events.Post(Events.Reporter, "p2", Events.Us(15, 2)), Ct);

        await store.UnfollowAsync([Events.Rep], Ct);
        await listener.RefreshAsync(Ct);
        await listener.HandleAsync(Events.Post(Events.Rep, "p3", Events.Us(15, 3)), Ct);

        Assert.Equal([Events.PostUri(Events.Reporter, "p2")], await OnFeed());
    }
}

/// <summary>Tokens like the ones Bluesky sends with a request for a feed, signed with made-up keys.</summary>
public sealed class ViewerKey : IDisposable
{
    private readonly ECDsa key;

    public ViewerKey(bool k256 = true)
    {
        key = ECDsa.Create(k256 ? ECCurve.CreateFromFriendlyName("secp256k1") : ECCurve.NamedCurves.nistP256);
        Algorithm = k256 ? "ES256K" : "ES256";
        var q = key.ExportParameters(false).Q;
        byte[] point = [.. k256 ? new byte[] { 0xE7, 0x01 } : [0x80, 0x24], (byte)(q.Y![^1] % 2 == 0 ? 2 : 3), .. q.X!];
        Multibase = "z" + Base58(point);
    }

    public string Algorithm { get; }
    public string Multibase { get; }

    public string Token(string issuer, string audience, DateTimeOffset expires, string? call = "app.bsky.feed.getFeedSkeleton")
    {
        var header = Url(Encoding.UTF8.GetBytes($$"""{"typ":"JWT","alg":"{{Algorithm}}"}"""));
        var claims = new JsonObject { ["iss"] = issuer, ["aud"] = audience, ["exp"] = expires.ToUnixTimeSeconds() };
        if (call is not null)
        {
            claims["lxm"] = call;
        }
        var body = Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{body}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{body}.{Url(signature)}";
    }

    private static string Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Base58(byte[] bytes)
    {
        const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var value = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        var text = new StringBuilder();
        while (value > 0)
        {
            text.Insert(0, Alphabet[(int)(value % 58)]);
            value /= 58;
        }
        return new string('1', bytes.TakeWhile(b => b == 0).Count()) + text;
    }

    public void Dispose() => key.Dispose();
}

public sealed class KnownKeys : IDidKeys
{
    public Dictionary<string, string> Keys { get; } = [];

    public Task<string?> SigningKeyAsync(string did, CancellationToken cancellationToken) =>
        Task.FromResult(Keys.GetValueOrDefault(did));
}

public sealed class FeedViewersTests
{
    private const string Us = "did:web:social.example.com";
    private const string Viewer = "did:plc:viewer";
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly KnownKeys keys = new();
    private readonly FeedViewers viewers;

    public FeedViewersTests() =>
        viewers = new FeedViewers(keys, Options.Create(new ListeningOptions { FeedViewers = "@Reader.Example.com, did:plc:viewer" }), new FixedTime(Now));

    [Fact]
    public void Reads_the_configured_viewers_as_bare_lower_case_names() =>
        Assert.Equal(["did:plc:viewer", "reader.example.com"], viewers.Allowed.Order());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_the_viewer_signed_for_us_names_the_viewer(bool k256)
    {
        using var key = new ViewerKey(k256);
        keys.Keys[Viewer] = key.Multibase;

        Assert.Equal(Viewer, await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us, Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
        Assert.Equal(Viewer, await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us, Now.AddMinutes(1), call: null), Us, FeedViewers.Skeleton, Ct));
        // Named with the feed service's name on our DID, as a request passed on by the viewer's own server can be.
        Assert.Equal(Viewer, await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us + "#bsky_fg", Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
        Assert.Equal(Viewer, await viewers.ViewerAsync(
            "Bearer " + key.Token(Viewer, Us, Now.AddMinutes(1), call: FeedViewers.Interactions), Us, FeedViewers.Interactions, Ct));
    }

    [Fact]
    public async Task A_token_for_someone_else_or_another_call_or_another_time_names_nobody()
    {
        using var key = new ViewerKey();
        using var other = new ViewerKey();
        keys.Keys[Viewer] = key.Multibase;

        Assert.Null(await viewers.ViewerAsync(null, Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer not.a.token", Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token(Viewer, "did:web:elsewhere.example.com", Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us, Now.AddMinutes(-5)), Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us, Now.AddMinutes(1), call: "com.atproto.repo.createRecord"), Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us, Now.AddMinutes(1)), Us, FeedViewers.Interactions, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token(Viewer, Us + "#other", Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + other.Token(Viewer, Us, Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
        Assert.Null(await viewers.ViewerAsync("Bearer " + key.Token("did:plc:unknown", Us, Now.AddMinutes(1)), Us, FeedViewers.Skeleton, Ct));
    }
}
