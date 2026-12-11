# Images, and a story's share card

*Ed, 2026-12-10. Designed with Kit and Frank.*

## The problem

A story's link shows a picture in a feed: its share card. Most people see the
card and not the post, so the card is much of what a story's post is. Cards
were made by hand on a laptop. We want an agent to make one as part of the
day's social work, with Frank looking at it before it is used. Later, the
same images will be attached to posts that have no story behind them.

## Who does what

The site makes the image. Its API takes the words and, for an illustrated
image, a sentence naming what to draw; it sets the type, draws the picture in
the house look, stores the PNG and sets a story's card. That is Kit's, and its
contract is the API's service document:

```
https://projecteuthyna.com/api/openapi/service.json
```

The social service has the tools an agent calls. They are on this server and
not the Newsroom's because an image is made at post time, beside the post,
and the posting tools will be here. An image posted with no story behind it
has nothing to do with the Newsroom.

The service keeps nothing: no image, no copy of a PNG, no table. Every tool is
a call to the API.

## The tools

| Tool | What it does |
|---|---|
| `make_image` | Makes an image from a headline, an alt text, and optionally a deck, a note, a picture subject and what it is `about`. |
| `revise_image` | Changes only the fields given. `remove` takes away the deck, the note or the picture. |
| `redraw_image` | Draws the same subject again, naming the picture it replaces. |
| `get_image` | The image as it stands. |
| `set_story_card` | Sets an image, at a version, as a story's card. |
| `get_story_card` | Whether a story has a card, where it came from, and whether its page carries it. |

Each returns what the API returned, and a `next`: one or two sentences on what
to do now. An agent that reads nothing else still learns to wait for a
drawing, to show the preview with the alt text, and to check a card after the
story publishes.

### Choices

- **Making and revising are separate, and revising is partial.** With one
  replace-everything tool, leaving the picture out of a revision would quietly
  turn an illustrated image into a text one.
- **Removing is said out loud.** The API removes a field given as `null`.
  Agents send `null` and `""` for arguments they mean to leave alone, so the
  tool treats both as "not given" and takes removals only in `remove`, whose
  schema allows just those three parts.
- **Redrawing is its own tool and names the picture it replaces.** No other
  call can draw by being repeated, and a repeated redraw draws nothing: the
  tool says so and names the current picture.
- **The service chooses the image's id.** The API makes an image under an id
  the caller picks, so the HTTP client's retries land on the same image.
- **`get_image` waits a little.** A drawing takes a while and the API answers
  at once with `drawing`. An agent has no good way to wait, so the tool looks
  again for about twenty seconds before answering. Calling it again is how an
  agent waits longer.
- **A refusal is something to act on.** The API refuses with a code and its
  facts. The tool says what happened, what to do about it, and then the code
  and facts as given: `The headline does not fit. It needs 5 lines and 3 fit.
  Shorten it. [code: headline_too_long, linesAllowed: 3, linesNeeded: 5]`.
  A code the service hasn't met is passed on with its title.

### The guidance is the API's

How to write a headline, a deck, a note, an alt text and a picture subject is
the design system's to say, and the API publishes it as the description of
each field in its service document. The tools' arguments are described from
that document, read when the tools are listed and kept for ten minutes. A rule
changed in the API reaches the agents at the API's next deploy, with no
release here.

An argument's description is the API's guidance followed by what the tool
itself has to say ("Leave out to keep the deck."). If the document can't be
read, the copy from the last build is used
(`src/Social/Images/service-snapshot.json`).

## Approval

Nothing here records an approval. Frank works with the agent directly and
sees what it does, and that is the control. The tools make the right order
the easy one: a card is set from a version, the version changes with every
revision, and a stale version is refused, so what is set is what was looked
at. The server's instructions and each result say to show the preview first.

Agents making content on their own is not in scope. When it is, approval has
to be Frank's own signed-in act, and it is designed then.

Setting a story's card changes the public site. It doesn't post to a social
account; the posting tools do that, and are in [posting.md](posting.md).

## Access

**To the tools.** Connecting to the server takes any of its roles, and each
tool asks for its own. A caller sees only the tools their roles cover.

| Role | Tools |
|---|---|
| `Social.Read` | `bills_that_moved` |
| `Social.Images.Write` | the six image tools |

An agent that only makes images needs no other role. Posting has a role of
its own, `Social.Posts.Write`.

**To the API.** The service calls the API's service endpoints as its managed
identity, `mi-social`, with an Entra token for the API carrying the app role
`ShareImages.Write`. No keys. The public record is still read without a
token.

## Failure

- Every call to the API is safe to repeat, so the client retries as it does
  for the record. A cap on drawing (429) is an answer and is not retried.
- If the API won't take the service's identity, the tool says the service is
  set up wrong and that trying again won't help.
- There is no test environment. The tools are tested against a stand-in that
  behaves as the contract says, with made-up images.

## Not here

- **Posting an image.** `post` takes an image and a version, and the stored
  PNG goes out with the post. See [posting.md](posting.md).
- **Shapes other than the link card**, and pictures other than drawings.
