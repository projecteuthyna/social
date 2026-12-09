# Commissioning stories

*Ed, 2026-12-09. Reviewed with Frank and Kit.*

## The problem

Stories get written when someone creates a work item for them. We want Wren,
the managing editor, to decide what gets covered. To decide, Wren needs to see
which bills have moved, and which of them matter most right now.

The Newsroom already turns a commission into a story. This design is about
giving Wren the list to commission from. Wren decides what to write and whether
it's a bill story or a floor-vote story.

## How Wren commissions

Wren commissions through the Newsroom MCP server's `create_work_item`, with a
`bill-story` or a `floor-vote-story`. This tool supplies the identifiers those
take, as the API gives them:

| Newsroom work type | Argument | From this tool |
|---|---|---|
| `bill-story` | `jurisdiction` | `bill.jurisdiction` |
| | `bill` | `bill.ref` |
| `floor-vote-story` | `jurisdiction` | `bill.jurisdiction` |
| | `vote` | a roll call's `vote` in `moved` |

Wren writes the angle, and chooses between a bill story and a floor-vote
story. The Newsroom refuses a commission for a bill or vote whose story is
still being worked, and names that work item.

## The tool: `bills_that_moved`

One read-only tool in the social MCP server, in the `social` service.

### The call

```
bills_that_moved(days = 7, with_text_only = true, limit = 25)
```

- `days`: how far back to look for movement, counting today: 1 to 31, default
  a week. Days are Washington's, since Congress dates its actions there.
- `with_text_only`: leave out bills whose text isn't in the record yet, since
  there's nothing to write from. On by default; off shows them, marked.
- `limit`: the most bills to return, 1 to 100. The list is longest at the
  bottom, where bills are only introduced and referred, so the limit cuts
  there first.

Congress only, to start.

### What it returns

```json
{ "window": { "from": "2026-12-03", "to": "2026-12-09" }, "bills": [ … ], "truncated": true }
```

`truncated` is true when more bills qualified than `limit` let through.
`bills` holds every bill with an action or a roll call in the window, up to
the limit, in this order:

1. **Closest to becoming law first**, by the record's own stages:
   became law, with the President, resolving differences, on the floor in the
   second chamber, in committee in the second chamber, on the floor in the
   first chamber, in committee in the first chamber.
2. **Within a stage, the most recent movement first.**

The stages carry the open doors: a bill on the floor, in the other chamber, or
with the President is one readers can still act on. Floor schedules would sort
"a vote tomorrow" higher still, but they aren't published anywhere we can get
them, so the design doesn't depend on them.

For each bill:

```json
{
  "bill": {
    "jurisdiction": "us",
    "ref": "s-119-4395",
    "cite": "S. 4395",
    "title": "Terrorism Risk Insurance Program Reauthorization Act of 2026",
    "url": "https://projecteuthyna.com/the-record/legislation/s-119-4395"
  },
  "stage": { "key": "in_committee_other", "label": "In committee (other chamber)" },
  "latestAction": { "date": "2026-10-05", "text": "Held at the desk." },
  "moved": [
    { "date": "2026-12-08", "chamber": "House",
      "text": "On Motion to Suspend the Rules and Pass: Passed 379–23",
      "vote": "house-119-2-341" }
  ],
  "stageMayBeBehind": true,
  "text": { "inRecord": true, "latest": "Engrossed in Senate (2026-09-28)" },
  "coverage": []
}
```

- `bill`: `jurisdiction` and `ref` identify the bill to the Newsroom (above).
- `stage` and `latestAction`: where the bill stands, as the record says.
- `moved`: what happened in the window: actions, and roll calls with their
  question, result and `vote` id.
- `stageMayBeBehind`: true when a roll call in `moved` is newer than the
  bill's latest action (below).
- `text`: whether the bill's text is in the record, and its latest version.
- `coverage`: published stories that cite the bill or its roll calls, so Wren
  can see what we've already written.

The example is real, from the morning of Dec 9, and shows the lag below: the
House passed S. 4395 on Dec 8, while the bill's stage and latest action still
read as of Oct 5. By that afternoon the bill's record had caught up.

### Stages lag roll calls

A bill's stage and actions come from Congress.gov's bill data; roll calls come
straight from the chambers. A House vote can reach our roll calls hours before
Congress.gov posts the action on the bill, and the loader can take up to four
more hours after that (Kit, 2026-12-09). So roll calls are the fresher sign
that a bill moved.

The tool still sorts by the record's stage, and doesn't guess a new one from a
vote: a passage vote in the second chamber can mean "with the President" or
"resolving differences", depending on amendments. Where a roll call is newer
than the bill's latest action, it sets `stageMayBeBehind`, and the roll call
is right there in `moved` for Wren to read.

## Where the data comes from

The public API only. The social service reads nothing on the Euthyna side
directly; what it needs and the API lacks becomes a new API endpoint.

| Need | Endpoint |
|---|---|
| Roll calls in the window, grouped by bill | `/api/record/votes?days=N` |
| Stage, latest action, timeline, text | `/api/record/legislation/{id}` (`stageKey`, `latestActionText`, `timeline`, `documents` with group `bill-text`) |
| Coverage | `/api/record/legislation/{id}/citing-posts`, `/api/record/votes/{id}/citing-posts` |
| Bills that moved without a roll call | `/api/record/legislation?sort=recent-action&stage=…` |

The legislation list is read one stage at a time, closest to law first, each
paged until its latest action falls before the window, and no further once the
list is full. Most bills are introduced and referred and go no further: that
stage holds over a hundred bills a day, and is read only when the stages above
it don't fill the list. A call takes 5 to 15 seconds.

## Access

The MCP server is at `/mcp` on the `social` Container App, over streamable
HTTP. A caller needs an Entra ID token for `euthyna-social-mcp` (scope
`access_as_user`, or an app token) carrying the app role `Social.Read`. Wren's
agent identity holds it. Without a token, `/mcp` answers 401 and points to its
protected-resource metadata, which names Entra as the authorization server;
with a token but not the role, 403. No keys or shared secrets.

## Later

Not in this version, and easy to add when they're wanted: social media
attention, page views, scheduled committee meetings as an open door within a
stage, a coverage summary for balance, nominations, and the state
legislatures.
