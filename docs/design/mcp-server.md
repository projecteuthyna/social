# The MCP server

Decided 2026-12-09.

The social service serves an MCP server for the Copilot agents, and for anyone
else we let connect. This is what every tool on it shares.

## Identity

It introduces itself as **Euthyna Social**, beside the **Euthyna Newsroom**:

| Field | Value |
|---|---|
| Name | `euthyna-social` |
| Title, shown to people | `Euthyna Social` |
| Description | Project Euthyna's social media platform: the bills to commission stories from, the images that go out with a story or a post, posting to our social accounts, the Euthyna Feed, and the social accounts we hold for legislators. |
| Website | `https://projecteuthyna.com/` |
| Icon | the site's `favicon.svg` |
| Version | the commit it was built from |

The same title names the server in its protected-resource metadata. Some
clients ask for a name when someone adds the server (Copilot Studio does);
enter `Euthyna Social` and the description above, so it reads the same
everywhere.

## Instructions

The server sends agents a short orientation when they connect: what it's for,
that its tools return facts with their sources, how its results feed the
Newsroom, how an image is made, shown and used, and how posting works: to
look at the outbox first, to check a post before asking for it, and that a
request that is waiting is not posted; what the follow list is and that
publishing the feed is public; and that checking a member's account is the
agent's work, and how an account in doubt is kept. It's in
`src/Social/Mcp/ServerIdentity.cs`, and
changes with the tools: each tool's own description says what it returns, and
the instructions say how the tools fit together and with the Newsroom.

## Transport

Streamable HTTP at `/mcp`, stateless, so any replica answers any request.
Clients on the older `initialize` handshake get the same name and
instructions.

## Access

A caller needs an Entra ID token for `euthyna-social-mcp` (scope
`api://636c4e39-a881-447f-aff0-4f17b887913c/access_as_user`, or an app token)
carrying one of its app roles. Connecting takes any of them, and each tool
asks for its own, so a caller sees and can call only the tools their roles
cover.

| Role | Tools |
|---|---|
| `Social.Read` | The tools that read: `bills_that_moved`, and `our_accounts`, `our_outbox`, `our_posts` and `check_post`, and `follow_list`, `feed_status` and `scored_posts`, and `member_socials`. |
| `Social.Images.Write` | The tools that make images and set a story's card. See [images.md](images.md). |
| `Social.Posts.Write` | The tools that act on our social accounts: `post`, `repost`, `like`, `follow` and `withdraw`, and `check_post`. See [posting.md](posting.md). And the tools that change the follow list, publish the feeds and say what the feed is for: `add_to_follow_list`, `set_account_kind`, `remove_from_follow_list`, `publish_feed` and `set_feed_topic`. See [listening.md](listening.md). |
| `Social.Members.Write` | The tools that change the social accounts we hold for legislators, which their pages on the site draw from: `add_member_social`, `update_member_social` and `remove_member_social`. See [members-accounts.md](members-accounts.md). |

- No token: 401, pointing to `/.well-known/oauth-protected-resource/mcp`,
  which names the service itself as the authorization server and the scope
  to ask for.
- A token with none of the roles: 403.

`/healthz` and `/` stay open. The server itself uses no keys or shared secrets.

### Signing in

Claude and Copilot Studio follow the MCP authorization spec: they register
themselves with the authorization server, then sign in with the
authorization-code flow and PKCE, sending a `resource` parameter. Entra has no
registration endpoint, and its token endpoint refuses `resource` beside a
scope. So the service stands in front of Entra, as the Euthyna Newsroom's
server does (`src/Social/Mcp/McpSignIn.cs`):

| Endpoint | What it does |
|---|---|
| `/.well-known/oauth-authorization-server` | Names the three below. |
| `POST /register` | Hands every client the public client `euthyna-social-mcp-client`. No secret. |
| `GET /authorize` | Redirects to Entra's, with this server's scope and the client's own callback, state and PKCE challenge. |
| `POST /token` | Entra's, with `resource` taken out. |

Entra signs every token and `/mcp` validates it as before. A callback a client
uses has to be a redirect URI on `euthyna-social-mcp-client`, in its
public-client platform, and in `McpSignIn.RedirectUris`. The [Social Desk](social-desk.md)
signs people in through the same endpoints and comes back to `/desk/signin`.

## The URL

Today the server is at:

```
https://social.whitewave-c5d00cd8.westus2.azurecontainerapps.io/mcp
```

That's the Container App's generated address: long, and it would change if the
app or its environment were recreated. Every client stores the URL it was
given, so the URL we hand out should be one we control, on our domain:

```
https://social.projecteuthyna.com/mcp
```

`social`, not `mcp`, because the service will do more than serve MCP.

The service answers under any hostname it's reached by, and its metadata names
whichever one the client used, so the two addresses can both work while
clients move over. Tokens don't depend on the hostname: their audience is the
Entra app.

Setting it up is outside this repository: a CNAME and a verification TXT
record in the `projecteuthyna.com` zone, and the hostname with a managed
certificate on the Container App. The deploy doesn't touch the app's hostnames,
so it survives deploys.

## Connecting

- **Claude** (a custom connector): the URL above, nothing else. Claude
  discovers the sign-in endpoints and registers itself. The person
  connecting needs one of the server's roles.
- **Copilot Studio:** add an MCP server with the URL above, name
  `Euthyna Social` and the description above, and OAuth 2.0 with dynamic
  discovery. If Copilot Studio gives the connection its own callback URL,
  add it to `euthyna-social-mcp-client` and `McpSignIn.RedirectUris`.

Claude connects this way and has used every tool (2026-12-11). Copilot Studio
has used `bills_that_moved`; the image tools haven't been tried from it yet.
What we learn connecting goes here.
