namespace Social.Posting;

/// <summary>How the service posts: our accounts, where their credentials are, and how requests are paced.</summary>
public sealed class PostingOptions
{
    /// <summary>The key vault that holds the platforms' credentials. The service reads it as its managed identity.</summary>
    public Uri? Vault { get; set; }

    /// <summary>Our accounts, by a short key that only configuration uses.</summary>
    public Dictionary<string, AccountOptions> Accounts { get; set; } = [];

    public DatabaseOptions Database { get; set; } = new();

    /// <summary>The least time between two acts aimed at other accounts, from one account of ours.</summary>
    public TimeSpan OutreachGap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a reply, quote or mention may wait before it is no longer worth sending.</summary>
    public TimeSpan OutreachLifetime { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How long a post of our own is retried while its platform doesn't answer.</summary>
    public TimeSpan OwnPostLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a repost, like or follow may wait before it is dropped.</summary>
    public TimeSpan ActLifetime { get; set; } = TimeSpan.FromDays(1);

    /// <summary>An identical request within this long of the first is a repeat.</summary>
    public TimeSpan RepeatWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long <c>post</c> waits for a request that can go at once, so it can answer with the URL.</summary>
    public TimeSpan AnswerWait { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>How often the sender looks at the outbox when nothing has nudged it.</summary>
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A request still marked as being sent after this long was cut off by a restart.</summary>
    public TimeSpan Stuck { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long failed and lapsed requests stay in <c>our_outbox</c>.</summary>
    public TimeSpan OutboxMemory { get; set; } = TimeSpan.FromDays(2);

    public Uri BlueskyPds { get; set; } = new("https://bsky.social/xrpc/");

    /// <summary>Bluesky's public reads: no session, no credential.</summary>
    public Uri BlueskyAppView { get; set; } = new("https://api.bsky.app/xrpc/");

    public Uri FacebookGraph { get; set; } = new("https://graph.facebook.com/v24.0/");
    public Uri ThreadsGraph { get; set; } = new("https://graph.threads.net/v1.0/");
    public Uri ThreadsRefresh { get; set; } = new("https://graph.threads.net/refresh_access_token");

    /// <summary>Meta refreshes a Threads token only once it is this old.</summary>
    public TimeSpan ThreadsRefreshAfter { get; set; } = TimeSpan.FromHours(24);

    public IReadOnlyList<Account> AllAccounts() =>
        [.. Accounts.Values.Where(a => !string.IsNullOrWhiteSpace(a.Handle)).Select(a => a.ToAccount()).OrderBy(a => a.Name, StringComparer.Ordinal)];
}

public sealed class AccountOptions
{
    /// <summary>bluesky, facebook or threads.</summary>
    public string Platform { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>The platform's own id for the account: a DID, a Page id, a Threads user id.</summary>
    public string Id { get; set; } = "";

    /// <summary>What we use the account for, as an agent choosing between accounts reads it.</summary>
    public string For { get; set; } = "";

    /// <summary>The name of the secret in the vault that holds the account's credential.</summary>
    public string Secret { get; set; } = "";

    public Account ToAccount() => new($"{Platform}:{Handle}", Platform, Handle, Url, Id, For, Secret);
}

/// <summary>One of our accounts. Its name is what an agent passes to say which account to act as.</summary>
public sealed record Account(string Name, string Platform, string Handle, string Url, string Id, string For, string Secret);

public sealed class DatabaseOptions
{
    /// <summary>The Postgres server. Left empty, requests are kept in memory: for tests and a laptop only.</summary>
    public string Host { get; set; } = "";
    public string Name { get; set; } = "social";

    /// <summary>The Postgres role, which is the managed identity's name. It signs in with an Entra token.</summary>
    public string Username { get; set; } = "mi-social";

    /// <summary>A whole connection string, for a test database that takes a password.</summary>
    public string ConnectionString { get; set; } = "";
}
