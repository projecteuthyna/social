# Listening: the post archive, the Euthyna Feed and its scoring

*2026-12-12. The first step of listening on Bluesky.*

## What this is for

Three things, all built from one reading of Bluesky's public stream of posts:

- **An archive of the public posts in English**, kept for seven days, so a
  question nobody had thought of when a post was written can still be
  answered from it.
- **The Euthyna Feed**, a real Bluesky feed, opened in the Bluesky app like
  any other, that shows the posts of the accounts on a follow list we keep.

- **A score for each post on the feed**, saying whether the post is like
  what the feed is for, and a second feed, **Euthyna Not**, of the posts the
  scoring leaves out.

The feed is the followed accounts' posts in the order they were made, less
the ones the scoring leaves out, which Euthyna Not shows instead. The
Bluesky app reports what a viewer does with the posts of both feeds,
including "show more like this" and "show less like this"; the service keeps
those signals, and the scoring learns from them.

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

One replica reads the stream. Two would both write the archive.

## The archive

A new post goes to the archive when [its language tags](#which-posts-are-kept)
say English or it has none, exactly as Jetstream sent it: one event to a
line, the lines gathered into gzip files, in the `jetstream` container of the
storage account.

```
posts/2026/12/12/15/1797087660000000.jsonl.gz
      year month day hour (UTC)   time of the file's first post, in microseconds
```

- A file is closed and written every five minutes, sooner if it reaches
  32 MB uncompressed, and always when the hour changes, so a file holds posts
  from one hour only.
- A day is about 2.5 million posts and about 0.7 GB as stored. The files are
  compressed because a question is answered by scanning them, and a smaller
  file is read faster.
- The reader's place in the stream moves forward only when a file has been
  written. If storage refuses a file, the service drops what it holds in
  memory and reads the stream again from its place, so a post is lost only
  if storage stays down longer than Jetstream replays.
- Storage deletes each file seven days after it was written. The service
  never deletes one.

### Which posts are kept

A post carries the languages its author's app declared for it, in `langs`.
The archive keeps a post when:

- **one of its tags is English**: `en`, or a variant such as `en-US`,
  whatever else it is tagged with; or
- **it has no tag**: no `langs`, or an empty one.

A post tagged only with other languages is not archived. This is fixed in
the code, not a setting. It decides the archive only: a followed account's
post goes on the feed and is scored whatever its language.

The tag is a declaration, not a reading of the words, so the archive holds
some posts that aren't English and lacks some that are.

Posts with no tag are kept because of what they are. In the archive's posts
of 2026-12-15, 3.45 million of them:

| | Share of posts |
|---|---|
| Tagged English | 58% |
| Tagged only with other languages | 28% |
| No tag | 14% |

- The untagged posts came from 44,000 of the day's 573,000 accounts, and a
  thousand of those made half of them. Nine in ten came from accounts that
  tagged nothing all day: these are posting tools, not people using the app.
- Over half carried a link, against under a fifth of the posts tagged
  English, and few were replies.
- By a language detector run over a sample, about two thirds of the untagged
  posts with enough words to judge were English. They were about a quarter
  of the day's English posts carrying a link.

So leaving them out would lose much of what publishers post. About half of
them are not English or have no words, and whether to keep them is open.

Only new posts are archived. Edits, deletions, reposts and likes are not, so
a post its author deleted stays in the archive until its file ages out. The
container is private: the service writes to it with its managed identity, and
reading it takes a grant on the container.

The archive is collected social media. None of it goes in this repository or
in a workflow's log, and the service logs counts and fault names, never an
event.

## The follow list

The follow list is a table in the service's database: an account's DID, its
handle and name when it was added, when, and its [kind](#which-accounts-it-applies-to).
It is not our Bluesky account's
follows. Adding to it follows nobody, the accounts aren't told, and nobody
on Bluesky can read it.

| The agent asks | Tool | Role |
|---|---|---|
| Who is on the list? | `follow_list` | `Social.Read` |
| Is the feed working? | `feed_status` | `Social.Read` |
| What does the scoring leave out, and why? | `scored_posts` | `Social.Read` |
| Add these accounts | `add_to_follow_list` | `Social.Posts.Write` |
| Say what kind of account these are | `set_account_kind` | `Social.Posts.Write` |
| Take these accounts off | `remove_from_follow_list` | `Social.Posts.Write` |
| Publish a feed, or rename it | `publish_feed` | `Social.Posts.Write` |
| Say what the feed is for | `set_feed_topic` | `Social.Posts.Write` |

`add_to_follow_list` takes up to 100 handles, profile URLs or DIDs, and the
kind they are, looks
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
| `/xrpc/app.bsky.feed.describeFeedGenerator` | The two feeds it serves: the Euthyna Feed and [Euthyna Not](#euthyna-not). |
| `/xrpc/app.bsky.feed.getFeedSkeleton` | A page of the feed asked for: post addresses newest first, each repost with its reason, and a cursor for the next page. |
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

Marks also come from the [Social Desk](social-desk.md), where a person marks
posts by hand. It writes `requestMore` and `requestLess` as the viewer
`entra:<the person's object id>`, and `markCleared` when a mark is taken
back. A post whose latest mark is cleared is no longer an example.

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
- A batch that names a feed other than the service's two is not kept. A
  signal given on Euthyna Not counts as one given on the feed does.
- A batch over 256 KB is refused.

The signals are a record of what named people looked at and did. They stay
in the database: none goes in this repository or a log.

The signals change nothing on the feed, which is still every followed
account's posts in order. They are what the [scoring](#scoring) learns from.
`feed_status` counts them by event, which is how to tell that the app is
sending them; no tool reads them one by one.

### Publishing

`publish_feed` writes a feed's record on our Bluesky account: the Euthyna
Feed's, or with `feed` set to `not`, Euthyna Not's. The record has a name
(up to 24 characters) and a description (up to 300), pointing at the
hostname the tool was called on and saying the service accepts
interactions. It replaces the record if there is one, so
it also renames the feed, and repoints it if the service's hostname changes.
Publishing is public and in our name: an agent calls it only with words a
person has agreed to.

`feed_status` reports whether the reader is connected and how far behind it
is, when the archive was last written, how many accounts and posts the feed
has, how many viewers are set, how many signals are kept by event, and
for each of the two feeds whether Bluesky has the record, can reach the
service it names, and has been told the service accepts interactions. A
record published before the service took signals doesn't say so until it is
published again. It also reports the scoring: see [below](#what-the-tools-show).

## Scoring

Some followed accounts post on everything. A news service's posts are partly
about Congress and partly about sport, and a rule written for one publisher's
links or one account's habits would have to be written again for the next.
So the scoring has one mechanism for every account, and it goes by examples,
not rules.

### Which accounts it applies to

An account is followed for one of two reasons, and its kind says which.

| Kind | Followed for | The scoring |
|---|---|---|
| `member`: a sitting member of Congress | Who it is. | Never leaves its posts out. |
| `committee`: a committee or party caucus of Congress | Who it is. | Never leaves its posts out. |
| `news` | What its posts say. | Applies. |
| `organisation`: a party organisation, an advocacy group | What its posts say. | Applies. |
| `other`: any account not sorted yet | What its posts say. | Applies. |

That a post is a legislator's is not something the scoring could learn: it
reads a post's words and never its author. So the kind decides first. What
a member or a committee posts or reposts is on the feed whatever it scores,
and is never on Euthyna Not.

Every post is still scored, whoever put it on the feed, and a viewer's mark
on any post is an example, in both directions. A mark means the post is on
or off the feed's topic by what it says, so a member's post about a vote
teaches the scoring as well as a news story about it does.

`set_account_kind` changes the kind of accounts already on the list, and
takes effect at once for the posts already on the feed.

### How a post is scored

1. **The post's words become a vector.** An embedding model turns a text into
   384 numbers, so that texts about the same thing come out close together.
   The words read are what the author wrote, the title and description of
   the link the post carries, the descriptions of its images, and the words
   of a post it quotes. A news post is often a few words and a link, and the
   link's card says what the story is, whoever the publisher.
2. **The vector is compared with examples.** There are examples of what
   belongs on the feed and examples of what doesn't. The three closest of
   each kind are taken.
3. **The score is the difference**: how close the post is, on average, to its
   three nearest belonging examples, less how close it is to its three
   nearest examples of what doesn't belong. Over zero, the post is more like
   what the feed is for. Under the line, which is zero unless changed, the
   scoring would leave it out.

A post Bluesky no longer has, or one with no words, has no score, and is
never counted as left out.

### The examples

There are two kinds.

- **The topic**: sentences in plain words, some describing what belongs and
  some describing what doesn't. They are where the scoring starts, before
  any viewer has said anything. `set_feed_topic` replaces them, and can move
  the line. Each sentence says what a thing is ("Sports: games, scores, teams
  and players"), never what it isn't: to the model, "nothing to do with
  Congress" is a sentence about Congress.
- **The posts viewers marked.** A post a viewer chose "Show less like this"
  on is an example of what doesn't belong. A post they chose "Show more like
  this" on, or liked, reposted, replied to, quoted or shared, is an example
  of what belongs. What was chosen from the menu decides, the later choice
  if there are two, whatever else the viewer did with the post. Seeing a
  post, or opening it, makes it no example.

There is no training step. A mark is an example as soon as it is given, and
counts from the next post scored. As marked posts accumulate they matter more
than the topic's sentences, because a post is usually closer to another post
than to a description.

A post's own mark is never among the examples it is scored against, so a
score always says what the scoring would have made of the post unprompted.

Every viewer's marks go into one set of examples, for every account's posts.
That fits what a mark is taken to mean: this post doesn't belong on the feed,
whoever posted it.

### When it happens

Every few seconds the service looks for posts on the feed with no score, asks
Bluesky for them, and scores them. One path covers posts, reposts, and the
posts that were on the feed before the scoring existed or while the service
was restarting. A post's score is the one it was given when it arrived:
later marks change the scores of later posts, not of that one. When the topic
changes, the posts already scored are scored again, over a few minutes.

### The model

[all-MiniLM-L6-v2](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2),
a small sentence-embedding model under the Apache-2.0 licence, in ONNX form
with 8-bit weights: a 23 MB file. It runs inside the service on ONNX Runtime.
No request leaves the service to score a post, and there is no charge by use.

- **The build fetches it** with `scripts/fetch-model.sh`, from one commit of
  the publisher's repository, and checks both files against SHA-256 hashes
  kept in the script. A file that has changed fails the build.
- **It is data, not a program.** An ONNX file describes arithmetic for the
  runtime to carry out.
- **Without it nothing is scored.** A copy of the service with no model
  file, as on a laptop, serves the feed as before, and so does one where the
  model fails to load.
- **A post takes about 8 ms** on one core, and the service has a quarter of
  one. The followed accounts post a few times a minute.

### Euthyna Not

A second feed, served by the same service to the same viewers, of the posts
scored under the line that an account the scoring applies to put on the
feed, newest first. It is how a person sees what the scoring
leaves out without reading scores: if the posts there are the noise, the
scoring is working. A "Show more like this" on a post there is the correction
for a post that shouldn't be: it makes the post an example of what belongs.

A post is on Euthyna Not by the score it was given. Marking it doesn't move
it; the mark shows in the posts that follow. A post waiting for its score is
on the feed and not on Euthyna Not.

### Filtering

The feed leaves out exactly the posts Euthyna Not shows. That is the
`Listening:Filtering` setting, on unless the deployment says otherwise; no
tool changes it. Off, every post is on the feed whatever its score, and
Euthyna Not shows what the scoring would leave out. Leaving a post out
deletes nothing: it is still scored, still on Euthyna Not, and back on the
feed when its score rises.

- **A post with no score is kept.** One waiting to be scored, one with no
  words and one from a copy of the service with no model are all on the
  feed. A post can so be on the feed for a few seconds before its score
  takes it off.
- **The kinds that are always in stay in.** A member's or a committee's post
  is on the feed whatever it scores.
- **The marks correct both ways.** "Show less like this"
  on the feed marks a post the scoring wrongly kept, and "Show more like
  this" on Euthyna Not marks one it wrongly left out.

### What the tools show

`feed_status` reports, under `scoring`: how many of the feed's posts are
scored, waiting, without anything to score, and under the line; the topic's
sentences and the line; how many marked posts are examples of each kind; and
the agreement.

**The agreement** is the measure of whether the scoring is good enough to
filter with. For every marked post, the service scores it as if its own mark
hadn't been given, and counts: of the posts marked as not belonging, how many
the scoring would have left out; of the posts marked as belonging, how many
it would have kept. Both counts near their totals, over enough marks, is the
case for switching filtering on.

`scored_posts` lists the feed's newest posts that are left out (or
kept, or all), each with its address on Bluesky, the account that put it on
the feed, its score, and the examples it is closest to now: a sentence of
the topic, or the address of a marked post. The closest examples are the
reason for a score. The tool returns no post's words.

### What is kept

For each post on the feed: its address, the model's name, its vector, its
score and when it was scored. Not its words. A vector is dropped when its
post leaves the feed, unless a viewer marked the post: an example is kept as
long as its signal is. The topic is kept as its sentences and their vectors.

## Storage

| Where | What |
|---|---|
| Blob container `jetstream` | The archive. |
| Postgres `follow_list` | The accounts followed. |
| Postgres `feed_entries` | The pointers on the feed, at most seven days of them. |
| Postgres `feed_signals` | What viewers did with the feed's posts, a row for each signal. |
| Postgres `post_scores` | Each scored post's vector and score. |
| Postgres `feed_topic` | What the feed is for: the topic's sentences, their vectors and the line. |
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
| `Filtering` | Whether the feed leaves out the posts scored under the line. On unless set to `false`. |
| `ModelFolder` | Where the embedding model's files are. The image has them in `model`, beside the service. |

Scoring runs where `Enabled` is on and the model is there.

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

The scoring was run locally on 2026-12-12 with the model, a Postgres 17 and
the live stream:

- 400 recent public posts by three news services were put on the feed, read
  from Bluesky and scored within a minute, with no fault.
- With only the topic's sentences as examples, about two thirds of those
  posts scored under the line. By a rough check against keywords, about 19
  in 20 posts on sport and entertainment were under it and about 17 in 20
  posts naming Congress, the president or the courts were over it. The posts
  under the line that weren't sport were mostly business, crime and other
  countries' news.
- The service started with the model inside the image it is deployed in,
  held to the Container App's half a gibibyte and quarter of a core.
- The tests run the real model where `SOCIAL_TEST_MODEL` names its folder,
  as the workflow does, and a stand-in that counts words elsewhere.

Not checked until deployed: how much memory the service uses with the model
loaded while it reads the stream and writes the archive, and how the scoring
does against a viewer's own marks, which is what the agreement is for.

## Not built

- Reading the archive through a tool. It is read from storage directly.
- The agreement by kind of account, and switching filtering on for one kind
  before another.
- Ranking.
- Weighting recent marks over old ones.
- Scoring a post again when the model changes. A vector made by one model
  can't be compared with another's.
- A tool that reads the signals one by one.
- Backfilling an account's earlier posts when it is added.
