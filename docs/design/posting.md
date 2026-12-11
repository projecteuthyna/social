# Posting

*Ed, 2026-12-11. The first step of the social tools.*

## The problem

Our agents need to post to our social accounts: on several platforms, and not
only links to stories. A post may point at a page in the record, carry an
image, answer someone, or put someone else's post in front of our readers.

The tools here are the first part of a larger set, laid out by the work a
social media manager does: see what is happening, decide what deserves
attention, say something or lend attention to someone, and learn from how it
went. This step is the saying, and the smaller acts beside it: reposts, likes
and follows. Reading what is said to us and about what we cover comes after
it and uses what is built here.

## An agent asks; the service posts

No tool posts. A tool takes a request, and the service sends each request
when its turn comes. That is what lets the service space out what goes to
other accounts now, and it is where scheduled posts and an approval step
would go later, as states a request waits in, without changing a tool.

Requests are kept in Postgres, and one sender works through them.

## The tools

| The agent asks | Tool | What comes back |
|---|---|---|
| Which accounts do we have, and which is for what? | `our_accounts` | Each account: its name, platform, handle and URL, what we use it for, and the platform's rules for a post. |
| Will this post work? | `check_post` | Takes what `post` takes and sends nothing. The text as it will appear, its length against the limit, the link as it will be sent and its card, each mention, the post it answers or quotes, when it would go out, and every problem that would stop it. |
| Say it. | `post` | A request and its state: `sent` with the post's URL, or `waiting` with about when. |
| Put their post in front of our readers. | `repost` | A request, as `post` gives. `subject` is the post, with its author and how it starts. |
| Show we saw it. | `like` | The same. |
| Keep up with them. | `follow` | The same. `subject` is the account, with its name and how it describes itself. |
| What's going out, and did anything fail? | `our_outbox` | What is waiting, and what failed or lapsed in the last two days, with why. |
| Stop that one. | `withdraw` | Takes back a request that hasn't been sent. |
| What have we said? | `our_posts` | Our recent posts, read from the accounts themselves, with counts where the platform gives them. |

Each result carries a `next`: a sentence or two on what to do now.

### Choices

- **The account is an argument, and there is no default.** No tool is named
  for a platform, so a new platform, or a second account on one, adds no
  tools. An account's name is its platform and handle,
  `bluesky:projecteuthyna.com`. A name the service doesn't know is refused
  with the list of the ones it does.
- **One post, one account.** What reads well differs by platform and so do
  the limits, and a call that succeeded on two accounts and failed on a third
  is hard to report and retry. The same words on three accounts is three
  calls.
- **`check_post` takes exactly what `post` takes.** What was checked and
  shown to a person is what gets asked for. `post` runs the same checks and
  refuses a post with a problem, naming every problem, with nothing sent.
- **The link is its own argument.** The service puts it where the platform
  wants it, as a card. Nothing is guessed from where a URL sits in the text.
  A URL written in the text is still a link, without a card.
- **A post takes a link or images, not both.** The platforms disagree about
  what the two together look like. To have both, the URL goes in the text.
- **An image is posted at the version that was looked at.** Images come from
  `make_image`, by id and version. A revised image is refused until its new
  version is named, and what is uploaded is checked against the stored file's
  hash.
- **Waiting is not posted.** A request that has to wait comes back `waiting`,
  and its `next` says so, so an agent doesn't tell anyone a post is out when
  it isn't.
- **The common case is one call.** A post of our own with nothing ahead of it
  goes out within seconds, and `post` waits those seconds to answer `sent`
  with the URL.
- **There is no edit and no delete.** `withdraw` takes back what hasn't gone
  out, and the agent asks again. A wrong post is corrected in the open, as
  the strategy says.
- **A reply can name a request.** A reply to our own post that hasn't gone
  out yet has no URL, so `reply_to` takes a request's id as well. That is how
  a thread is asked for in order. If the request it answers never goes out,
  the reply fails and says why.
- **A repost, a like and a follow are requests too.** They wait, fail and
  show in `our_outbox` as a post does, and each says what it was of. Doing
  what is already done changes nothing: the service asks the platform first
  whether we have, and leaves it as it is. That also makes one that "may have
  gone out" safe to ask for again.
- **`our_accounts` says what each account can do.** `can` lists reply, quote,
  repost, like and follow as the service has them for that platform. A tool
  asked for what its account can't do refuses, saying so.
- **`our_posts` reads the platforms.** They are the record of what we've
  posted, including posts made by hand. The service adds only what the
  platforms don't know: which request made a post, and what it was about.

## A request

| State | Meaning |
|---|---|
| `waiting` | Accepted, not sent. The result says about when, and how many are ahead of it. |
| `sending` | Being sent now. |
| `sent` | Posted, with the post's URL. |
| `failed` | Not posted, or not known to be. `failure` says which, why, and what to do. |
| `lapsed` | It waited too long to still be worth sending. |
| `withdrawn` | Taken back before it was sent. |

### Pacing

An account that reaches out to others in bursts is taken for spam. So what is
aimed at another account (a reply to them, a quote of them, a mention of
them, a follow of them) goes out one at a time for each account of ours, five
minutes apart, oldest first. Our own posts, replies in our own threads, likes
and reposts aren't paced.

The spacing is a setting, the same on every platform until we learn that one
needs something else.

### Lapsing

A reply sent hours late into a conversation that has moved on is worse than
none. A request aimed at another account lapses after two hours of waiting.
A post of our own waits only when its platform doesn't answer: it is tried
again, with longer pauses, and fails after an hour. A repost, a like or a
follow keeps for a day.

### Repeats

A request identical to one that is waiting, or that went out in the last ten
minutes, is refused, and the refusal names the first. An agent that asks
again after a timeout can't post twice.

### Never twice

Posting can't be undone or safely repeated, so the sender is strict about
what it retries:

- Everything before the one call that makes the post (signing in, reading a
  card, uploading a picture) is retried when the platform doesn't answer.
- If the platform answers that call with an error, nothing was posted: a
  refusal fails the request with the platform's words, and "busy" is tried
  again later.
- If that call is cut off, nobody can say whether the post exists. The
  request fails, saying so, and is never sent again on its own. The same
  goes for a request the service was sending when it was restarted.

A failure can happen after the conversation that asked has ended. So the
server's instructions tell every agent to look at `our_outbox` when it starts
work, and to tell the person it is working with about anything there.

## What each platform does with a post

| | Bluesky | Facebook Page | Threads |
|---|---|---|---|
| Length | 300, counted as a reader counts | 63,206 | 500 |
| A link | A card the service builds from the page's Open Graph tags, uploading its picture | A card Facebook builds | A card Threads builds |
| Images | Up to 4, with alt text | 1, with alt text | 1, with alt text |
| A reply | Under any post | Not built | Under our own posts |
| A quote | Yes | Not built | Not built |
| Repost, like, follow | Yes | Not built | Not built |
| Mentions | `@handle.domain`, checked to exist; an unknown one is refused | None | `@username`, as typed; can't be checked |
| Hashtags | Each becomes a tag | Left to Facebook | The first becomes the post's topic tag and leaves the text |

"Not built" is about this service, not the platform: those wait until we know
what our accounts are allowed to do there, which is learned by trying.

- **Our links are tagged.** A link to projecteuthyna.com goes out with
  `?via=bsky`, `?via=facebook` or `?via=threads`, which is how the site
  counts the readers a post brought. The agent never writes the tag.
- **Bluesky builds nothing from text.** Links, hashtags and mentions are
  placed by the service, by byte offset, and a link's card and its picture
  are made by the service.
- **Threads takes two calls**, one to make the post and one to publish it.
  It allows one topic tag and shows it beside our name, so the first hashtag
  is sent as the topic and taken out of the text. `check_post` shows the text
  as it will appear.
- **Facebook posts as the Page.** The stored credential is exchanged for the
  Page's own token each time.

## Credentials

The platforms issue their own credentials. They are kept in the key vault.
The service reads one when it needs it, as its managed identity, and keeps it
in the process: never in settings, a log or a tool's result. The vault's
address and the secrets' names are configuration given to the Container App
by the deploy, not values in this repository.

- **Bluesky:** an app password opens one session, kept for the life of the
  process and renewed when it expires.
- **Facebook:** a token that doesn't expire.
- **Threads:** a token that lives 60 days. It is read from the vault for
  every post, refreshed once it is a day old, and the new one stored back.
  One that goes unused for 60 days has to be replaced by hand.

A credential that stops working fails the request, saying that someone has
to renew it.

## The database

`outbox_requests` in the `social` database: one row a request. The columns
are what a request is found by (state, account, fingerprint, URL, times), and
a `jsonb` column holds the whole of it. This is the service's first table.

- **The service makes its own tables** when it starts, from a list of changes
  in the code, each applied once. A `social_schema` table records which.
- **A change of state names the state it expects**, so only one caller moves
  a request on.
- **Only one sender has the turn**, held as a Postgres advisory lock. A
  deploy runs the old and new copies of the service side by side for a
  moment; the lock keeps them from both sending, and from breaking the
  spacing between them.
- **It signs in with an Entra token** as `mi-social`. There is no password.

A request holds a post's words, which are ours. Nothing collected from social
media is kept here.

## Approval

Nothing here records an approval. The person works with the agent and sees
what it does: `check_post` is what the agent shows them, and `post` takes the
same arguments. The server's instructions and each result say to show the
check first.

Agents posting on their own is not in scope. When it is, approval is a state
a request waits in, given by a person's own signed-in act.

## Access

| Role | Tools |
|---|---|
| `Social.Read` | `our_accounts`, `our_outbox`, `our_posts`, `check_post` |
| `Social.Posts.Write` | `post`, `repost`, `like`, `follow`, `withdraw`, `check_post` |

Checking sends nothing, so either role can do it.

## Tests

There is no test environment and no test account. The platforms are stood in
for by handlers that behave as their APIs' contracts say, over made-up
accounts and posts, and the store is tested against a real Postgres 17 in the
workflow. What the stand-ins can't show is whether a platform really accepts
what we send, so each kind of post is proved the first time a real one is
wanted, with a person watching.

## Not here yet

- **Replies and mentions of us**, reading a thread or an account, and what is
  being said about what we cover.
- **Scheduling and approval**, as states a request waits in.
- **Replies and quotes on Facebook, replies under other accounts' posts and
  quotes on Threads, and reposts, likes and follows on both.**
- **Undoing** a repost, a like or a follow.
