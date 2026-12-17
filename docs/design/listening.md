# Listening: the post archive, the tallies and the channels

*2026-12-16. Listening on Bluesky. This replaces the Euthyna Feed and its
follow list, which were the first step and are gone.*

## What this is for

A **channel** is the discourse on one topic: the posts, from anyone on
Bluesky, that are about it. A person and an agent read the same channel and
correct it the same way. The first channel is the legislative agenda: what
Congress's agenda is, and what people say it should and shouldn't be.

Four things are built from one reading of Bluesky's public stream of posts:

- **An archive of the public posts in English**, kept for seven days, so a
  question nobody had thought of when a post was written can still be
  answered from it.
- **A tally for each account**: how it posts and what answers it draws.
- **A gate**: the tallies say whose posts are worth reading closely, since
  the stream is sixty posts a second and reading each closely costs more
  than the service has.
- **The channels**: each post through the gate is scored against every
  channel, and kept, as a pointer, where it comes near one.

Nobody chooses the accounts. An account's posts are read because of how it
posts, which the service sees for itself, and a channel can be made for any
topic without changing who is read.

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
  archived twice or counted twice, and scoring it twice changes nothing.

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

A post tagged only with other languages is not archived, counted or scored.
This is fixed in the code, not a setting.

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

## The tallies

For every account whose posts are kept, the service holds seven numbers in
memory:

| Count | What adds to it |
|---|---|
| Posts | Each post kept. |
| Its own | Each of those that isn't a reply to another account. |
| Linked | Each that carries a link: a link card, or else a link in its words. |
| Main site, and its votes | The site most of its links go to. |
| Responses | Each reply to, quote of and repost of its posts by another account. |

and the time of the last change.

- **Counts fade.** Before a count is added to, it is multiplied by a half
  for every 14 days since it last changed. A post from two weeks ago counts
  half, one from a month ago a quarter. There is no window to slide and no
  history to keep: an account that changes how it posts changes its tally
  over a few weeks, and one that stops is forgotten.
- **The main site is a running majority.** A link to the main site adds a
  vote and a link anywhere else takes one away; with no votes left, the next
  link's site becomes the main one. The share of links that go to the main
  site is read from the votes: (votes / linked + 1) / 2. It needs no list of
  every site an account has linked to.
- **A response is counted for the account answered**, whoever answers. A
  reply or quote in another language isn't counted; a repost carries no
  language and is.
- **An account gone quiet is forgotten**: no change for two days, and fewer
  than two posts and two responses left after fading. Most accounts post
  once and never again, and this keeps the tallies to the accounts that
  matter. A day's posts come from about 430,000 accounts, whose tallies take
  a few tens of megabytes.

The tallies are worked in memory, because every post and repost changes one
and the stream is fast. They are saved to Postgres each time an archive file
is written, about every five minutes, and only the tallies that changed in
that time are written. The save carries the time of the last event counted,
in the same transaction. After a restart the service loads the tallies and
the stream replays from the last archive file; an event at or before the
saved time has been counted and is not counted again. So a restart neither
loses a count nor doubles one. Moving to another Jetstream host can count a
few seconds twice, since the hosts' clocks differ.

The tallies start empty and take about two weeks to settle. They aren't
filled from the archive.

## The gate

A post is sent to be scored when its author's tally, with the post counted
in it, says one of two things, or when the post is drawn:

| Why | When |
|---|---|
| **Publisher** | At least 10 posts, at least 70% of them its own, at least 50% with a link, and at least 70% of its links to one site. |
| **Attention** | At least 25 responses a day. |
| **Draw** | Neither, and the post is one of 1 in 50 chosen by a hash of its address. |

- The gate knows nothing of any topic. It asks how an account posts, never
  what about, so it doesn't decide in advance what a channel will find.
- "Publisher" is the shape of an account that posts what it publishes: a
  newsroom, a magazine, a blog, an agency, and also a weather service or a
  bot. The scoring sorts those out.
- Responses a day is the faded count divided by the days the counting has
  run, weighted as the counts are, so it is a rate from the first day.
- The draw is why an account nobody has heard of can turn up in a channel,
  and it gives a measure of what the gate misses. The same post is always
  drawn or always not.
- A reply to another account isn't scored: without the post it answers its
  words say too little. A reply to the author's own post, a thread, is.
- A post with fewer than 25 characters to read isn't scored.

The thresholds are settings, under `Listening:Gate`.

By the archive's posts of 2026-12-15, counted from empty tallies, the gate
sends about 265,000 posts a day to be scored, three a second: about 208,000
from publishers, 37,000 from accounts that draw attention and 21,000 from
the draw. The archive holds no reposts, so the count for attention is low,
and tallies that have settled will name more publishers.

## Channels

A channel is data, kept in Postgres: a key, a name, and a definition.

- **Sentences that say what belongs**, and **sentences that say what
  doesn't**: plain English, up to twelve of each.
- **A line**: the score a post needs. It starts at 0.
- **A closeness**: how near a post must be to what belongs. It starts at
  0.3.

With no channel kept, the service makes the first: `legislative-agenda`,
with the sentences in `Channels.cs`. A channel's sentences, line and
closeness are changed on the Social Desk.

### How a post is scored

1. The model turns the post's words into a vector, a list of 384 numbers,
   so that texts about the same thing come out close together.
2. For each channel, the vector is compared with the channel's examples of
   what belongs and of what doesn't. **Closeness** is the average
   similarity to the three nearest examples of what belongs. The **score**
   is closeness less the same average over what doesn't belong.
3. The post is **in the channel** when its score is at or over the line and
   its closeness is at or over the channel's. It is **just outside** when
   it is short of either by no more than 0.05.
4. A post that is neither, for every channel, is dropped: nothing of it is
   kept.

Both numbers are needed. Nearly everything that passes the gate is about
something else, and is as far from what belongs as from what doesn't: its
score is near zero either way, and only its closeness says it is nowhere
near. The score then decides among the posts that are near.

A post's words are what its author wrote, the title and description of its
link card, and the descriptions of its pictures. All of that is in the post
as the stream carries it, so scoring a post asks nothing of Bluesky. The
words of a post it quotes aren't in it, and aren't read.

### The examples

A channel's examples are its sentences and the posts people marked:

- **More** on a post says it belongs in the channel.
- **Less** says it doesn't.

A mark is kept as it was made, with who made it and when, and the latest
mark on a post decides. A mark taken back leaves the post no example. A
marked post is an example by its vector, which the service holds, so only a
post the service kept can be marked.

After a mark, or a change to a channel's sentences, the channel's kept posts
are scored again, a few hundred at a time. Posts that were dropped as nowhere
near are not read again: a change reaches them only as new posts arrive.

**Agreement** is how the scoring does on the marked posts, each scored as if
its own mark hadn't been made: of the posts marked Less, how many it leaves
out, and of those marked More, how many it puts in.

### When it happens

One worker scores posts in the order the gate sends them, fifty at a time.
Before the reader's place in the stream moves past an archive file, it waits
for the posts sent from that file to be scored and kept, so a restart loses
none of them. If more are waiting than `ScoringQueue` (5,000), new ones are
passed over and counted, and `listening_status` says so.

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
  file, as on a laptop, reads the stream, writes the archive and keeps the
  tallies, and has no channels. So does one where the model fails to load.
- **A post takes about 9 ms** on one core, and the service has a quarter of
  one. The gate sends it about three posts a second.

### What is kept

For each post in a channel or just outside one: its address, its author's
DID, its time, why the gate sent it, the model's name, its vector, and its
score and closeness for each channel it came near. Not its words: a page
that shows a channel reads each post from Bluesky, so a post its author
deleted is gone from the page too.

Kept posts are dropped after seven days, unless someone marked them: an
example is kept as long as its mark is.

## What the tool shows

`listening_status` is the one tool, and it reads. It says whether the
stream is being read and how far behind, when the archive was last written,
how many accounts have a tally and since when, how many posts the gate has
sent and why, what the scoring has done with them, and for each channel its
sentences, its line and closeness, how many posts are in it and just
outside it, and the agreement.

## The feeds that were here

The service used to serve two Bluesky feeds, Euthyna and Euthyna Not. Their
records on our Bluesky account are deleted by the service when it starts,
for each key in `Listening:RetiredFeeds`, and the service no longer answers
Bluesky's requests for a feed.

## Storage

| Where | What |
|---|---|
| Blob container `jetstream` | The archive. |
| Postgres `account_tallies` | Each account's tally. |
| Postgres `channels` | Each channel's name and definition, with its sentences' vectors. |
| Postgres `scored_posts` | Each kept post: who wrote it, when, why it was scored, and its vector. |
| Postgres `channel_posts` | Each kept post's score and closeness for a channel. |
| Postgres `channel_marks` | The marks, a row for each as it was made. |
| Postgres `listening_state` | The reader's place in the stream, and how far the tallies have counted. |

The firehose never passes through Postgres. A few thousand tallies are
written every five minutes, and a few thousand posts a day are kept.

## Settings

Under `Listening`, with the defaults in `ListeningOptions.cs`. The ones a
deployment sets:

| Setting | Meaning |
|---|---|
| `Enabled` | Whether this copy reads the stream and scores. Off in tests. |
| `ArchiveContainer` | The container's URL. A `file://` folder on a laptop; unset, posts are read and not kept. |
| `ModelFolder` | Where the embedding model's files are. The image has them in `model`, beside the service. |
| `RetiredFeeds` | The keys of feed records to delete from our Bluesky account at start. |

## Checked

On 2026-12-16, locally.

**The archive's posts of 2026-12-15, replayed through the tallies, the gate
and the scoring**, with the model:

- 2.5 million posts were kept and counted, from 435,000 accounts, in half a
  minute. The tallies took a few tens of megabytes.
- The gate sent 266,000 of them to be scored, as [the gate](#the-gate) says.
- Scoring took about 9 ms a post on one core.
- Of 12,000 posts scored for the legislative agenda with its sentences as
  the only examples, about 1 in 220 was in the channel and 1 in 80 just
  outside it. Over a day that is about 1,200 posts in the channel and 3,400
  beside it.
- Read by eye, the posts with a closeness over about 0.33 were nearly all
  about what Congress will or should take up. Between 0.30 and 0.33 more
  than half were. Under 0.27 most were not. So the closeness starts at 0.3,
  which lets in more than belongs: a wide first channel gives more to mark.
- The posts that didn't belong were mostly the same subject somewhere else:
  state legislatures and other countries' parliaments.

**The service against the live stream and a Postgres 17**, with the model:

- Posts tagged English or untagged arrived at about 34 a second. About
  15,000 tallies changed in five minutes and were saved with each archive
  file.
- The service was stopped and started. It wrote its last file and saved its
  tallies as it stopped, loaded 28,500 tallies as it started, and resumed
  the stream from its place. Over four files and the restart, no post was
  archived twice, none was out of order, and the stream had no gap. About 1
  post in 60 shares its time, to the microsecond, with the one before it.
- It used about 3% of one core and 260 MB.

**The Social Desk's page**, in a browser, against stand-in answers from the
service and real posts read from Bluesky: the two views, the marks, why a
post is there, an account's counts, and changing a channel.

The tests run the real model where `SOCIAL_TEST_MODEL` names its folder and
a real Postgres where `SOCIAL_TEST_POSTGRES` names a database, as the
workflow does, and stand-ins elsewhere.

Not checked until deployed:

- How much memory the service uses with the tallies of a few days in it.
  The Container App has half a gibibyte.
- Deleting the two feeds' records from our Bluesky account.
- How the channel reads to a person, and how the scoring does against their
  marks, which is what the agreement is for.

## Not built

- An agent's tools for a channel: reading its posts, marking them, and
  changing its sentences. Only the Social Desk does these.
- Following a conversation out from a post in a channel: the replies to it
  and the posts that quote it.
- Letting a post join a channel late, when the attention it draws shows it
  mattered.
- Promoting an account because its posts keep landing in a channel.
- Ranking a channel's posts, and the small set of accounts a channel's
  discourse turns on.
- Pinning an account into a channel or blocking it from one.
- Counting distinct responders. Attention counts responses, so one account
  answering many times counts each time.
- Reading the words of a quoted post.
- Scoring kept posts again when the model changes. A vector made by one
  model can't be compared with another's.
- Publishing a channel as a Bluesky feed.
- Reading the archive through a tool. It is read from storage directly.
