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
| Description | Project Euthyna's social media platform: read-only tools over the public record, starting with the bills to commission stories from. |
| Website | `https://projecteuthyna.com/` |
| Icon | the site's `favicon.svg` |
| Version | the commit it was built from |

The same title names the server in its protected-resource metadata. Some
clients ask for a name when someone adds the server (Copilot Studio does);
enter `Euthyna Social` and the description above, so it reads the same
everywhere.

## Instructions

The server sends agents a short orientation when they connect: what it's for,
that its tools are read-only and return facts with their sources, and how its
results feed the Newsroom. It's in `src/Social/Mcp/ServerIdentity.cs`, and
changes with the tools: each tool's own description says what it returns, and
the instructions say how the tools fit together and with the Newsroom.

## Transport

Streamable HTTP at `/mcp`, stateless, so any replica answers any request.
Clients on the older `initialize` handshake get the same name and
instructions.

## Access

A caller needs an Entra ID token for `euthyna-social-mcp` (scope
`api://636c4e39-a881-447f-aff0-4f17b887913c/access_as_user`, or an app token)
carrying the app role `Social.Read`. Wren's agent identity holds it.

- No token: 401, pointing to `/.well-known/oauth-protected-resource/mcp`,
  which names Entra as the authorization server and the scope to ask for.
- A token without the role: 403.

`/healthz` and `/` stay open. No keys or shared secrets.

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

- **Copilot Studio:** add an MCP server with the URL above, name
  `Euthyna Social` and the description above, and OAuth 2.0 against Entra with
  the scope above.
- **Claude** (a custom connector): the URL above. Entra doesn't let clients
  register themselves, so the connector needs the client ID of
  `euthyna-social-mcp-client` (`0b188d53-6c89-4e94-b073-9e15b72156de`), with
  Claude's callback registered on that app, and the person connecting needs
  the `Social.Read` role.

Neither has been tried yet. What we learn connecting goes here.
