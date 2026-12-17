using Azure.Core;
using Npgsql;
using Social.Posting;

namespace Social.Storage;

/// <summary>
/// The service's one Postgres database: how it signs in, and its tables. The
/// tables are made by the changes below, in order, each applied once.
/// </summary>
public static class PostgresSchema
{
    // Any number, the same in every copy of the service.
    private const long SchemaLock = 7_203_511_001;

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
        """
        create table follow_list (
            did text primary key,
            handle text not null,
            name text,
            added_at timestamptz not null
        );
        create table feed_entries (
            id bigint generated always as identity primary key,
            post_uri text not null unique,
            post_did text not null,
            actor_did text not null,
            repost_uri text unique,
            at_us bigint not null
        );
        create index feed_entries_order on feed_entries (at_us desc, id desc);
        create index feed_entries_actor on feed_entries (actor_did);
        create table listening_state (
            name text primary key,
            value bigint not null
        );
        """,
        """
        create table feed_signals (
            id bigint generated always as identity primary key,
            viewer_did text not null,
            post_uri text not null,
            event text not null,
            view text,
            at timestamptz not null
        );
        create index feed_signals_post on feed_signals (post_uri);
        create index feed_signals_event on feed_signals (event, at desc);
        """,
        """
        create table post_scores (
            post_uri text primary key,
            model text not null,
            vector real[],
            score real,
            at timestamptz not null
        );
        create table feed_topic (
            id int primary key check (id = 1),
            doc jsonb not null
        );
        """,
        """
        alter table follow_list add column kind text not null default 'other';
        """,
        // Channels take the place of the feed built on a follow list. What that feed held is not carried over.
        """
        drop table feed_signals;
        drop table feed_entries;
        drop table follow_list;
        drop table post_scores;
        drop table feed_topic;
        create table account_tallies (
            did text primary key,
            posts real not null,
            originals real not null,
            linked real not null,
            site text,
            site_votes real not null,
            responses real not null,
            at_us bigint not null
        );
        create table channels (
            key text primary key,
            name text not null,
            doc jsonb not null,
            created_at timestamptz not null default now()
        );
        create table scored_posts (
            post_uri text primary key,
            author_did text not null,
            at_us bigint not null,
            why text not null,
            model text not null,
            vector real[] not null
        );
        create table channel_posts (
            channel text not null,
            post_uri text not null,
            at_us bigint not null,
            score real not null,
            closeness real not null,
            primary key (channel, post_uri)
        );
        create index channel_posts_order on channel_posts (channel, at_us desc, post_uri desc);
        create index channel_posts_post on channel_posts (post_uri);
        create table channel_marks (
            id bigint generated always as identity primary key,
            channel text not null,
            post_uri text not null,
            mark text not null,
            by text not null,
            at timestamptz not null
        );
        create index channel_marks_post on channel_marks (channel, post_uri, id desc);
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

    /// <summary>Makes the tables, if they aren't there. Safe to call again, and from several copies at once.</summary>
    public static async Task PrepareAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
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
}
