# Listening: the post archive and the Euthyna Feed

*2026-12-12. The first step of listening on Bluesky.*

## What this is for

Two things, both built from one reading of Bluesky's public stream of posts:

- **An archive of every public post**, kept for seven days, so a question
  nobody had thought of when a post was written can still be answered from
  it.
- **The Euthyna Feed**, a real Bluesky feed, opened in the Bluesky app like
  any other, that shows the posts of the accounts on a follow list we keep.

Nothing here ranks, scores or filters posts. The feed is the followed
accounts' posts in the order they were made. The Bluesky app reports what a
viewer does with the feed's posts, including "show more like this" and "show
less like this", and the service keeps those signals; they change nothing on
the feed yet.

## Reading the stream

The service holds one WebSocket connection to
[Jetstream](https://docs.bsky.app/blog/jetstream), Bluesky's stream of public
records as JSON, and asks it for two kinds of record: posts and reposts.
That is about 60 posts a second.

- **It keeps its place.** Every event carries a time in microseconds. The
  service saves the time of the last post it has stored, and after a restart
  or a dropped connection asks Jetstream to resume from there. Jetstream
  replays what was missed, for outages up to roughly a day.
- **It notices silence.** If nothing arrives for 60 seconds the connection is
  treated as dead and opened again.
- **It moves between hosts.** Bluesky runs four public Jetstream hosts. After
  three failures in a row the service moves to the next one, and resumes ten
  seconds earlier than its place, since the hosts' clocks aren't the same.
- **A repeated event does no harm.** A post replayed after a resume is not
  archived twice, and a post is on the feed once.

One replica reads the stream. Two would both archive everything.

## The archive

Every new post goes to the archive exactly as Jetstream sent it: one event to
a line, the lines gathered into gzip files, in the `jetstream` container of
the storage account.

```
posts/2026/12/12/15/1797087660000000.jsonl.gz
      year month day hour (UTC)   time of the file's first post, in microseconds
```

- A file is closed and written every five minutes, sooner if it reaches
  32 MB uncompressed, and always when the hour changes, so a file holds posts
  from one hour only.
- A day is about 5 GB of JSON and about 1.5 GB as stored. The files are
  compressed because a question is answered by scanning them, and a smaller
  file is read faster.
- The reader's place in the stream moves forward only when a file has been
  written. If storage refuses a file, the service drops what it holds in
  memory and reads the stream again from its place, so a post is lost only
  if storage stays down longer than Jetstream replays.
- Storage deletes each file seven days after it was written. The service
  never deletes one.

Only new posts are archived. Edits, deletions, reposts and likes are not, so
a post its author deleted stays in the archive until its file ages out. The
container is private: the service writes to it with its managed identity, and
reading it takes a grant on the container.

The archive is collected social media. None of it goes in this repository or
in a workflow's log, and the service logs counts and fault names, never an
event.

## The follow list

The follow list is a table in the service's database: an account's DID, its
handle and name when it was added, and when. It is not our Bluesky account's
follows. Adding to it follows nobody, the accounts aren't told, and nobody
on Bluesky can read it.

| The agent asks | Tool | Role |
|---|---|---|
| Who is on the list? | `follow_list` | `Social.Read` |
| Is the feed working? | `feed_status` | `Social.Read` |
| Add these accounts | `add_to_follow_list` | `Social.Posts.Write` |
| Take these accounts off | `remove_from_follow_list` | `Social.Posts.Write` |
| Publish the feed, or rename it | `publish_feed` | `Social.Posts.Write` |

`add_to_follow_list` takes up to 100 handles, profile URLs or DIDs, looks
each up on Bluesky, and answers with the accounts added, the ones already
there, and the names Bluesky doesn't know. The reader picks up a change to
the list within 30 seconds; a call to either tool on this replica applies it
at once.

## What goes on the feed

As each event arrives, the service checks it against the list:

| Event | On the feed when |
|---|---|
| A post, including a quote post | Its author is on the list. |
| A reply | Its author is on the list, and it answers the author's own post or a post by another account on the list. |
| A repost | The account reposting is on the list. The feed shows the original post, marked as reposted by that account. |
| A deleted post | It comes off the feed. |
| An undone repost | The post it put on the feed comes off. |

Replies to accounts that aren't on the list are left out: without the post
they answer, they read as half a conversation.

A post is on the feed once. If two followed accounts repost it, or one
reposts what another wrote, the first appearance stands.

The feed holds pointers, not posts: for each entry, the post's address, who
put it there, the repost's address if there is one, and the time. Entries
older than seven days are dropped. Taking an account off the list takes its
entries off the feed. An account's posts from before it was added don't
appear: the feed starts from when the account joined the list.

## Serving the feed to Bluesky

A Bluesky feed is a record on an account that names a service; the app asks
that service for a list of post addresses and fetches and draws the posts
itself. The service answers at four addresses:

| Address | What it answers |
|---|---|
| `/.well-known/did.json` | Who the service is on Bluesky's network: `did:web:` and its own hostname, serving feeds at that hostname. |
| `/xrpc/app.bsky.feed.describeFeedGenerator` | The one feed it serves. |
| `/xrpc/app.bsky.feed.getFeedSkeleton` | A page of the feed: post addresses newest first, each repost with its reason, and a cursor for the next page. |
| `/xrpc/app.bsky.feed.sendInteractions` | Nothing. It is where the app brings what viewers did with the feed's posts. See [Signals](#signals). |

A page is read from the database when it is asked for, so a post appears on
the feed as soon as it has been heard. The cursor is the time and number of
the last entry on the page, so scrolling back is stable while new posts
arrive at the top. A page is up to 100 entries, 50 unless asked.

### Who it shows posts to

The feed's name and description are public, as every feed's are. Its posts
are shown only to the viewers named in the `Listening:FeedViewers` setting, a
list of handles or DIDs that the deploy takes from the `FEED_VIEWERS`
variable of the GitHub environment. It is not in this repository.

Bluesky sends each request with a token signed by the viewer's own account
key, saying who is asking and that it is asking this service for a feed. The
service checks the signature against the key in the viewer's DID document
(both of the network's curves, secp256k1 and P-256), the audience, the
expiry, and the call it is for. A request with no token, a token that
doesn't check, or a viewer who isn't named gets an empty feed, not an error.
With no viewers set, everyone gets an empty feed.

### Signals

The feed's record says the service accepts interactions. For a feed that
says so, the Bluesky app adds "Show more like this" and "Show less like
this" to a post's menu, and reports what viewers do with the feed's posts to
the service in batches. The service keeps every one:

| Event | The viewer |
|---|---|
| `requestMore`, `requestLess` | Chose "Show more like this" or "Show less like this". |
| `interactionSeen` | Had the post on screen. |
| `clickthroughItem`, `clickthroughAuthor`, `clickthroughReposter`, `clickthroughEmbed` | Opened the post, its author, the account that reposted it, or what it embeds. |
| `interactionLike`, `interactionRepost`, `interactionReply`, `interactionQuote`, `interactionShare` | Liked, reposted, replied to, quoted or shared the post. |
| `interactionFollow` | Followed the post's author. |
| `interactionUnspecced` | Did something the app defines for itself. |

Bluesky can add events. Any event named the way these are is kept under its
name, so a new one isn't lost before the service knows what it means.

For each signal the service keeps the viewer's DID, the post's address, the
event, where the app says it happened (in the feed, or in a thread opened
from it), and the time the service received it. The app can attach a payload
to an event; that isn't kept.

- A signal is kept only from a viewer the feed shows posts to, checked the
  same way: a token the viewer's account signed, for this service and for
  this call. Anyone else gets the same empty answer, and nothing of theirs is
  kept.
- Signals are kept as they come. A post seen twice is two signals, and a
  "less" after a "more" leaves both, in order.
- A signal outlives the post's seven days on the feed, and the account's
  place on the follow list: it is about the post, not the feed. Nothing
  deletes a signal.
- A batch that names a feed other than this one is not kept.
- A batch over 256 KB is refused.

The signals are a record of what named people looked at and did. They stay
in the database: none goes in this repository or a log.

The signals change nothing yet. The feed is still every followed account's
posts in order. `feed_status` counts them by event, which is how to tell
that the app is sending them; no tool reads them one by one.

### Publishing

`publish_feed` writes the feed's record on our Bluesky account, with a name
(up to 24 characters) and a description (up to 300), pointing at the
hostname the tool was called on and saying the service accepts
interactions. It replaces the record if there is one, so
it also renames the feed, and repoints it if the service's hostname changes.
Publishing is public and in our name: an agent calls it only with words a
person has agreed to.

`feed_status` reports whether the reader is connected and how far behind it
is, when the archive was last written, how many accounts and posts the feed
has, how many viewers are set, how many signals are kept by event, and
whether Bluesky has the record, can reach the service it names, and has been
told the service accepts interactions. A record published before the service
took signals doesn't say so until it is published again.

## Storage

| Where | What |
|---|---|
| Blob container `jetstream` | The archive. |
| Postgres `follow_list` | The accounts followed. |
| Postgres `feed_entries` | The pointers on the feed, at most seven days of them. |
| Postgres `feed_signals` | What viewers did with the feed's posts, a row for each signal. |
| Postgres `listening_state` | The reader's place in the stream. |

The firehose never passes through Postgres. Only the followed accounts'
entries are written there, a few rows a minute at most.

## Settings

Under `Listening`, with the defaults in `ListeningOptions.cs`. The ones a
deployment sets:

| Setting | Meaning |
|---|---|
| `Enabled` | Whether this copy reads the stream. Off in tests. |
| `ArchiveContainer` | The container's URL. A `file://` folder on a laptop; unset, posts are read and not kept. |
| `FeedViewers` | Who the feed shows posts to. |

## Checked

Run locally against the live stream and a Postgres 17, on 2026-12-12:

- Posts arrived at about 60 a second, about 1,000 bytes each, and compressed
  to between a third and a quarter of that.
- Over ten files and a restart of the service, every post was in order and
  none was repeated.
- Posts by accounts put on the list appeared as feed entries within seconds.
- The service used about 2% of one core.

Not checked until it is deployed: writing to the blob container with the
managed identity, and the feed as the Bluesky app draws it.

Signals are tested against made-up requests in the shape of Bluesky's
[`sendInteractions`](https://docs.bsky.app/docs/api/app-bsky-feed-send-interactions)
schema. Not checked until deployed: that the app
shows the two menu items on this feed, which events it sends, and that its
requests reach the service signed as the tests assume.

## Not built

- Reading the archive through a tool. It is read from storage directly.
- Ranking, filtering, or more than one feed.
- Anything that uses the signals, or a tool that reads them.
- Backfilling an account's earlier posts when it is added.
