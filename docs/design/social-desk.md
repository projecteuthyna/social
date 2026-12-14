# The Social Desk

The Social Desk is the service's pages for people: where a person does our
social media work by hand. It is served by the same service as the MCP
server, under `/desk/`. Its first part is a Bluesky client.

It is drawn with the design system in [`design-system/`](../../design-system/README.md),
in the light theme only.

## The Bluesky client

A person reads the posts the Euthyna Feed kept and the ones it left out,
marks the ones the scoring got wrong, and acts on Bluesky as an account they
choose: replies, quotes, posts, likes, reposts and follows. Beside each post
they can see why it scored as it did and change our follow list.

### Who talks to whom

The page talks to two things, and they are kept apart.

| | The page asks | Signed in with |
|---|---|---|
| **Our service** | Which posts are in a view, each post's score and mark, why it scored so, the follow list, and a link's card. | Entra ID |
| **Bluesky** | The posts themselves (words, pictures, counts, threads, profiles), and every public act. | The chosen Bluesky account |

The service returns pointers to posts, never their words: the page reads each
post from Bluesky, as [listening.md](listening.md) has the feed do. Public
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
- `Social.Posts.Write` marks posts and changes the follow list.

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

### The three views

| View | Holds |
|---|---|
| **Euthyna** | What the scoring keeps: posts at or over the line, and every post of a member or committee. |
| **Euthyna Not** | What the scoring leaves out. |
| **Borderline** | Scored posts within `Desk:BorderlineMargin` (0.03) of the line, either side: where a mark teaches most. |

Each can be narrowed to posts not yet marked. The views show what the
scoring decides, whether or not `Listening:Filtering` is on, so marking can
start before the feed filters.

### Marking

Under every post is a strip, set apart from the public acts: **Less**,
**More**, the post's score and what the scoring did with it. A mark is saved
as soon as it is made and can be undone. Marks are kept where the feed's own
signals are (`feed_signals`), as `requestMore` and `requestLess` from the
viewer `entra:<the person's object id>`, so the scoring learns from them the
same way. Undo adds a `markCleared` row: the record keeps what happened, and
a post whose latest mark is cleared is no longer an example.

Above the posts the page says how often the scoring agrees with the marks.

Keys: `J` and `K` move, `M` and `L` mark More and Less, `U` undoes, `R`
replies, `O` opens the thread.

### Beside a post

- **Why this post is here**: its score against the line, and the marked
  posts and topic sentences it is closest to on each side.
- **Its author**: whether they are on our follow list, since when and as
  what kind, with add, remove and change of kind. The follow list is private
  and separate from following on Bluesky, which is its own button and a
  public act.

### What the service answers

Under `/desk/api`, all with a token:

| | |
|---|---|
| `GET me` | The person's name, and whether they can change things. |
| `GET feed?view=&unmarked=&cursor=` | A page of a view: pointers, authors, scores, marks; the counts; the agreement. |
| `GET why?post=` | Why a post scored as it did. |
| `POST marks` | Mark a post More or Less, or clear its mark. |
| `GET account?did=` | An account's place on the follow list. |
| `PUT follows`, `DELETE follows?did=` | Add to the list or set the kind; remove. |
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

- Notifications, search, and reading any feed but ours.
- Pictures and video in a post being written. A post can carry words, a
  link's card, and a quoted post.
- Other platforms.
