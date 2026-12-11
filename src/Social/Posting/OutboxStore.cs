using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Social.Posting;

/// <summary>
/// Where requests are kept. Every change of state names the state it expects
/// to find, so two senders can't both take the same request.
/// </summary>
public interface IOutboxStore
{
    /// <summary>Makes the tables, if they aren't there. Safe to call again.</summary>
    Task PrepareAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The sender's turn. Only one holder at a time, across every copy of the
    /// service; null when another has it.
    /// </summary>
    Task<IAsyncDisposable?> TakeTurnAsync(CancellationToken cancellationToken);

    Task AddAsync(PostRequest request, CancellationToken cancellationToken);

    Task<PostRequest?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Requests in any of the states, oldest first; with <paramref name="since"/>, only those made or finished after it.</summary>
    Task<IReadOnlyList<PostRequest>> ListAsync(IReadOnlyCollection<string> states, DateTimeOffset? since, CancellationToken cancellationToken);

    /// <summary>The newest request with this fingerprint that is still open, or was sent since <paramref name="sentSince"/>.</summary>
    Task<PostRequest?> RepeatAsync(string fingerprint, DateTimeOffset sentSince, CancellationToken cancellationToken);

    /// <summary>The sent requests that made the posts at these URLs.</summary>
    Task<IReadOnlyList<PostRequest>> ByUrlAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken);

    /// <summary>Writes the request as given, if it is still in <paramref name="expectedState"/>. False when it had moved on.</summary>
    Task<bool> UpdateAsync(PostRequest request, string expectedState, CancellationToken cancellationToken);
}

/// <summary>Requests kept in the process: for tests and a laptop. A restart forgets them.</summary>
public sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, PostRequest> requests = [];
    private readonly SemaphoreSlim turn = new(1, 1);

    public Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<IAsyncDisposable?> TakeTurnAsync(CancellationToken cancellationToken) =>
        await turn.WaitAsync(TimeSpan.Zero, cancellationToken) ? new Turn(turn) : null;

    private sealed class Turn(SemaphoreSlim turn) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            turn.Release();
            return ValueTask.CompletedTask;
        }
    }

    public Task AddAsync(PostRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(request.Id, request);
        }
        return Task.CompletedTask;
    }

    public Task<PostRequest?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(requests.GetValueOrDefault(id));
        }
    }

    public Task<IReadOnlyList<PostRequest>> ListAsync(
        IReadOnlyCollection<string> states, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<PostRequest>>([.. requests.Values
                .Where(r => states.Contains(r.State) && (since is null || (r.DoneAt ?? r.CreatedAt) >= since))
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)]);
        }
    }

    public Task<PostRequest?> RepeatAsync(string fingerprint, DateTimeOffset sentSince, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(requests.Values
                .Where(r => r.Fingerprint == fingerprint && (r.Open || (r.State == PostRequest.Sent && r.DoneAt >= sentSince)))
                .OrderByDescending(r => r.CreatedAt).FirstOrDefault());
        }
    }

    public Task<IReadOnlyList<PostRequest>> ByUrlAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<PostRequest>>([.. requests.Values.Where(r => r.Url is not null && urls.Contains(r.Url))]);
        }
    }

    public Task<bool> UpdateAsync(PostRequest request, string expectedState, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!requests.TryGetValue(request.Id, out var current) || current.State != expectedState)
            {
                return Task.FromResult(false);
            }
            requests[request.Id] = request;
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Requests in Postgres, so a deploy's restart loses none, and so the old and
/// new copies of the service that a deploy runs side by side can't both send
/// one. A request is a row: the columns are what it is found by, and
/// <c>doc</c> is the whole of it.
/// </summary>
public sealed class PostgresOutboxStore(NpgsqlDataSource database) : IOutboxStore
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    // Any two numbers, the same in every copy of the service.
    private const long SchemaLock = 7_203_511_001;
    private const long SenderLock = 7_203_511_002;

    /// <summary>The schema's changes, in order. Each is applied once, and never edited afterwards.</summary>
    private static readonly string[] Changes =
    [
        """
        create table outbox_requests (
            id uuid primary key,
            state text not null,
            account text not null,
            outreach boolean not null,
            fingerprint text not null,
            url text,
            created_at timestamptz not null,
            done_at timestamptz,
            doc jsonb not null
        );
        create index outbox_requests_state on outbox_requests (state);
        create index outbox_requests_fingerprint on outbox_requests (fingerprint);
        create index outbox_requests_url on outbox_requests (url) where url is not null;
        """,
    ];

    /// <summary>
    /// The data source for the service's database. It signs in as the managed
    /// identity with an Entra token for a password, so there is no password to keep.
    /// </summary>
    public static NpgsqlDataSource Connect(DatabaseOptions options, TokenCredential credential)
    {
        if (options.ConnectionString.Length > 0)
        {
            return NpgsqlDataSource.Create(options.ConnectionString);
        }
        var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
        {
            Host = options.Host, Database = options.Name, Username = options.Username,
            SslMode = SslMode.VerifyFull, MaxPoolSize = 10, Timeout = 15, CommandTimeout = 30,
        }.ConnectionString);
        var scope = new TokenRequestContext(["https://ossrdbms-aad.database.windows.net/.default"]);
        builder.UsePasswordProvider(
            _ => credential.GetToken(scope, default).Token,
            async (_, cancellationToken) => (await credential.GetTokenAsync(scope, cancellationToken)).Token);
        return builder.Build();
    }

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Run(connection, $"select pg_advisory_xact_lock({SchemaLock})", cancellationToken);
        await Run(connection, "create table if not exists social_schema (version int primary key, applied_at timestamptz not null default now())", cancellationToken);
        await using var read = new NpgsqlCommand("select coalesce(max(version), 0) from social_schema", connection);
        var applied = (int)(await read.ExecuteScalarAsync(cancellationToken))!;
        for (var version = applied + 1; version <= Changes.Length; version++)
        {
            await Run(connection, Changes[version - 1], cancellationToken);
            await Run(connection, $"insert into social_schema (version) values ({version})", cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task Run(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IAsyncDisposable?> TakeTurnAsync(CancellationToken cancellationToken)
    {
        var connection = await database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand($"select pg_try_advisory_lock({SenderLock})", connection);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
            {
                return new Turn(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return null;
    }

    /// <summary>The lock belongs to the connection, so a sender that dies lets go of it.</summary>
    private sealed class Turn(NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand($"select pg_advisory_unlock({SenderLock})", connection);
                await command.ExecuteScalarAsync();
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
            {
            }
            await connection.DisposeAsync();
        }
    }

    public async Task AddAsync(PostRequest request, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            insert into outbox_requests (id, state, account, outreach, fingerprint, url, created_at, done_at, doc)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            """);
        Fill(command, request);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> UpdateAsync(PostRequest request, string expectedState, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            update outbox_requests set state = $2, account = $3, outreach = $4, fingerprint = $5, url = $6,
                created_at = $7, done_at = $8, doc = $9
            where id = $1 and state = $10
            """);
        Fill(command, request);
        command.Parameters.AddWithValue(expectedState);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void Fill(NpgsqlCommand command, PostRequest request)
    {
        command.Parameters.AddWithValue(request.Id);
        command.Parameters.AddWithValue(request.State);
        command.Parameters.AddWithValue(request.Account);
        command.Parameters.AddWithValue(request.Outreach);
        command.Parameters.AddWithValue(request.Fingerprint);
        command.Parameters.AddWithValue((object?)request.Url ?? DBNull.Value);
        command.Parameters.AddWithValue(request.CreatedAt.ToUniversalTime());
        command.Parameters.AddWithValue(request.DoneAt is { } done ? done.ToUniversalTime() : DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(request, Json) });
    }

    public async Task<PostRequest?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select doc::text from outbox_requests where id = $1");
        command.Parameters.AddWithValue(id);
        return (await Read(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<PostRequest>> ListAsync(
        IReadOnlyCollection<string> states, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select doc::text from outbox_requests
            where state = any($1) and ($2::timestamptz is null or coalesce(done_at, created_at) >= $2)
            order by created_at, id
            """);
        command.Parameters.AddWithValue(states.ToArray());
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = since is { } s ? s.ToUniversalTime() : DBNull.Value });
        return await Read(command, cancellationToken);
    }

    public async Task<PostRequest?> RepeatAsync(string fingerprint, DateTimeOffset sentSince, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            """
            select doc::text from outbox_requests
            where fingerprint = $1 and (state in ('waiting', 'sending') or (state = 'sent' and done_at >= $2))
            order by created_at desc limit 1
            """);
        command.Parameters.AddWithValue(fingerprint);
        command.Parameters.AddWithValue(sentSince.ToUniversalTime());
        return (await Read(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<PostRequest>> ByUrlAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("select doc::text from outbox_requests where url = any($1)");
        command.Parameters.AddWithValue(urls.ToArray());
        return await Read(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<PostRequest>> Read(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<PostRequest>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(JsonSerializer.Deserialize<PostRequest>(reader.GetString(0), Json)!);
        }
        return found;
    }
}
