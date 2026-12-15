# Members' social accounts

## The problem

A reader who finds their legislators on projecteuthyna.com should be able to
reach them where they are, on social media. Each member's page has a place
for their accounts. No single source holds those accounts for every
government we cover, so we keep the list ourselves, and an agent fills it in
and keeps it right.

The same list serves the social work: who to tell about a story, and which
member a post came from.

## What the agent does

The agent has three jobs:

- say what a member's accounts are;
- check and update a member, or a collection of members, when asked;
- audit the list from time to time.

Finding an account, and making sure it is the member's, is the agent's work,
done on the web. The tools read and change what we hold and check nothing
about an account. An audit's progress is kept in a document of the agent's,
not in the service.

## Who does what

The site's API keeps the list, draws the member's page from it, and logs
every change, with the values before and after, so that a wrong change can be
put right. The social service has the tools an agent calls. It keeps nothing
itself: every tool is one call to the API.

## What we hold

A plain list of accounts for each member. A member can have any number of
accounts, of any kind, on any platform: three official accounts on X is three
entries.

```
id        a7f3
member    us / A000001 (Ada Madeup)
platform  bluesky
address   https://bsky.app/profile/madeup.example.test
handle    madeup.example.test
kind      official
canShow   true
note      linked from her official site's contact page
added     2026-12-15
changed   2026-12-15
```

- **`address`** is the account's own address on the platform. The API reads
  the platform and the handle from it. An account on a platform the site
  doesn't know is still held; its platform is the site's name and it has no
  handle.
- **`kind`** is `official` for the office's account, `campaign` for the
  campaign's and `personal` for the member's own.
- **`canShow`** says the account is OK to display. It does not say the account
  is displayed: the site has rules of its own. It shows only the platforms it
  has chosen to draw, and shows no accounts for a member who has left office.
  The tools don't report what a page shows.
- **`note`** is optional free text: where the account was found, or what is in
  doubt. Nothing requires or checks it.
- **There is no retired state.** An account that is wrong or in doubt stays in
  the list with `canShow` off and a note saying why, so the next search
  doesn't find it and add it again. Removing is for what should never have
  been added.

## The tools

| The agent's question | Tool | Role |
|---|---|---|
| What do we hold for these members? | `member_socials` | `Social.Read` |
| We found these. | `add_member_social` | `Social.Members.Write` |
| These changed. | `update_member_social` | `Social.Members.Write` |
| These shouldn't be here. | `remove_member_social` | `Social.Members.Write` |

The three that write have a role of their own because they change the public
site, not a social platform.

### Reading

`member_socials` takes one of four ways to say which members:

| Given | Answers |
|---|---|
| A jurisdiction and members' ids | Those members, each with what is held, an empty list included. |
| A name, or part of one | Every member who fits, in the jurisdiction if one is given. |
| An account's address | The member or members the account is held for. |
| A jurisdiction alone | Every member in it who holds an account, in pages. |

`platform`, `kind` and `canShow` narrow the accounts that count.

With **`missing`**, the answer turns round: the sitting members of the
jurisdiction who have no account that fits the filters, each with the website
we hold as a place to start looking. With no jurisdiction it covers every
jurisdiction.

| The agent asks | It passes |
|---|---|
| Who in Congress do we have nothing for? | `us`, missing |
| Who in Washington has no Bluesky account in our list? | `wa`, platform `bluesky`, missing |
| Who has no official account? | `us`, kind `official`, missing |

An answer comes in pages of 50 members, or `limit`, up to 200. Every answer
for a jurisdiction carries two counts: its sitting members, and the members
the answer covers. So "how complete is Congress?" is one call.
`missing` can't tell "we looked and they have none" from "no one has looked";
the agent's audit document holds that.

### Changing

Each of the three takes a list of up to 100. One account is a list of one, so
there are no separate bulk tools.

- **Each item stands on its own.** The result lists every item in the order
  given, as done or refused with the reason, and a refusal doesn't stop the
  rest. More than 100, or none, is refused before anything is sent.
- **Adding an account already held for that member changes nothing** and comes
  back as `held`, with the account as we hold it. The API names what was given
  that differs from what is held (the kind, `canShow` or the note), and the
  result says those weren't applied and that `update_member_social` would do
  it. A load that stopped halfway can
  be run again.
- **An account being added says whether it can be shown.** There is no
  default, because the answer puts an account on a public page.
- **A change gives only what changes**: the address, the kind, `canShow` or
  the note. An empty note removes the note. A change that gives nothing stops
  the call before anything is sent.
- **Accounts are changed and removed by id**, as `member_socials` gives it.

### Refusals

The API refuses little: a jurisdiction, member or account that doesn't exist;
a kind that isn't one of the three; something that isn't a web address; on
the platforms the site knows, a post or a share link in place of an account;
and a change that would give a member the same address twice. The tools pass each on as what happened, what to do about it, then
the API's code.

If the API doesn't answer, the tool says that what was done can't be told and
to read the members again. A call that changes something is sent once and not
retried.

## The calls

The tools call the site's API as the service's managed identity, with the
same token as the [image tools](images.md).

| Tool | Call |
|---|---|
| `member_socials` | `GET /api/members/socials` with `code`, `member` (repeated), `name`, `address`, `platform`, `kind`, `canShow`, `missing`, `limit`, `cursor` |
| `add_member_social` | `POST /api/members/socials` with `accounts` |
| `update_member_social` | `PATCH /api/members/socials` with `changes` |
| `remove_member_social` | `POST /api/members/socials/remove` with `ids` |

Their contract is the API's service document, the same one that describes the
image calls. The client is `src/Social/Members/MemberSocialsApi.cs`. Where the
API doesn't serve these calls, the tools say so.
