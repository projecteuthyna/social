# The Social Desk

The Social Desk is the service's pages for people: where a person does our
social media work by hand. It is served by the same service as the MCP
server, under `/desk/`. Its first part is a Bluesky client.

It is drawn with the design system in [`design-system/`](../../design-system/README.md),
in the light theme only.

## The Bluesky client

A person reads a channel: the posts the scoring put in it and the ones that
just missed it. They mark the ones the scoring got wrong, change what the
channel is for, and act on Bluesky as an account they choose: replies,
quotes, posts, likes, reposts and follows. Beside each post they can see why
it scored as it did and what the service has counted of its author.

### Who talks to whom

The page talks to two things, and they are kept apart.

| | The page asks | Signed in with |
|---|---|---|
| **Our service** | The channels, which posts are in a view, each post's score and mark, why it scored so, its author's counts, and a link's card. | Entra ID |
| **Bluesky** | The posts themselves (words, pictures, counts, threads, profiles), and every public act. | The chosen Bluesky account |

The service returns pointers to posts, never their words: the page reads each
post from Bluesky, so a post its author deleted is gone from the page. Public
acts go from the browser straight to Bluesky as the person's chosen account.
They don't pass through the service, and the service holds no session for
them. This is different from the posting tools in [posting.md](posting.md),
where an agent asks and the service sends from one of our accounts.

A public act is not a mark. Liking a post on the desk doesn't teach the
scoring; only More and Less do.

### Signing in to the service

The person signs in with Entra ID through the service's own sign-in
endpoints, the ones its MCP clients use ([mcp-server.md](mcp-server.md)),
with the authorization-code flow and PKCE. They come back to `/desk/signin`.
The token is kept in the browser and sent only to this service, and renewed
with its refresh token.

- `Social.Read` or `Social.Posts.Write` reads.
- `Social.Posts.Write` marks posts and changes a channel.

`https://<the service's address>/desk/signin` has to be a redirect URI on
`euthyna-social-mcp-client`, in its public-client platform.

### Bluesky accounts

Accounts are added in the page, not in settings. The person gives a handle,
signs in on that account's own Bluesky server (OAuth), and comes back. The
session is kept in the browser. A menu in the header switches between the
accounts added, adds another, or removes one, which also ends its session
on Bluesky. With no account chosen the page still reads, as anyone can, and
every public act asks for an account first.

Bluesky identifies the desk by a document the service serves at
`/desk/client-metadata.json`, so the desk works at whatever https address the
service has.

### A channel's two views

The page shows one channel at a time, the legislative agenda first; with
more than one channel, a menu beside the name chooses. [listening.md](listening.md)
says what a channel is and how a post comes to be in one.

| View | Holds |
|---|---|
| **In the channel** | The posts the scoring puts in the channel, newest first. |
| **Just outside** | The posts that missed it by no more than 0.05: where a mark teaches most. |

Each can be narrowed to posts not yet marked.

### Marking

Under every post is a strip, set apart from the public acts: **Less**,
**More**, and the post's score and closeness. Beside the author's name is
why the post was scored at all: its author posts like a publisher, draws
attention, or the post was drawn at random. A mark is saved as soon as it is
made and can be undone. It is kept in `channel_marks` as it was made, from
`entra:<the person's object id>`; undoing adds a row, so the record keeps
what happened, and a post whose latest mark is taken back is no longer an
example. After a mark the channel's kept posts are scored again.

Above the posts the page says how often the scoring agrees with the marks.

Keys: `J` and `K` move, `M` and `L` mark More and Less, `U` undoes, `R`
replies, `O` opens the thread.

### Beside a post

- **Why this post is here**: its score against the channel's line, its
  closeness against the channel's, and the sentences and marked posts it is
  closest to on each side.
- **Its author**: what the service has counted of the account (posts, how
  many are its own, how many carry a link, how many of the links go to one
  site, responses a day) beside what the gate asks for, and so why its posts
  are scored or aren't. Following on Bluesky is its own button, and a public
  act.
- **What the channel is for**: its sentences of what belongs and what
  doesn't, and the score and closeness a post needs. **Change the channel**
  opens them to be edited; saving scores the channel's kept posts again.

### What the service answers

Under `/desk/api`, all with a token:

| | |
|---|---|
| `GET me` | The person's name, and whether they can change things. |
| `GET channels` | Each channel: its name, sentences, line and closeness, its counts and its agreement. |
| `PUT channel` | Set a channel's sentences, line and closeness, or make a channel. |
| `GET posts?channel=&view=&unmarked=&cursor=` | A page of a view: pointers, authors, why each was scored, scores, marks; the counts; the agreement. |
| `GET why?channel=&post=` | Why a post scored as it did. |
| `POST marks` | Mark a post More or Less in a channel, or take its mark back. |
| `GET account?did=` | What the service has counted of an account, and what the gate asks for. |
| `GET link-card?url=`, `GET link-card/image?url=` | A link's card for a post being written, read by the service because a browser can't read another site's page. |

Open, with nothing of Euthyna's data in them: `/desk/`, its assets,
`/desk/config.json` and `/desk/client-metadata.json`.

### How it is built

The pages are TypeScript with Preact, in `src/desk/`, using Bluesky's own
libraries for OAuth and its API. `npm run build` there bundles them into
`src/Social/wwwroot/desk/` with the design system's tokens and fonts; the
image's build does the same. The service sends them with a content security
policy that lets scripts come only from the service.

### Not checked until deployed

Signing in with Entra ID from the page, and adding a Bluesky account, need
the service's real address; neither can be tried before then. The pages have
been run against made-up posts.

### Not built

- Notifications, search, and reading a Bluesky feed.
- Making a channel, or renaming one, from the page. The service takes both.
- Pictures and video in a post being written. A post can carry words, a
  link's card, and a quoted post.
- Other platforms.
