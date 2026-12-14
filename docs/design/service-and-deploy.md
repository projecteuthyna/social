# The service and how it deploys

Decided 2026-12-08.

## .NET 11

The platform is written in C# on .NET 11 and ASP.NET Core, matching the rest of
Project Euthyna's services: `global.json` pins SDK 11.0.100 with
`rollForward: latestFeature`, as the knowledge base does, and projects target
`net11.0`. One stack means one set of conventions across the system. .NET is
also first-class for what the platform leans on most: Entra ID and managed
identities, Dataverse and SharePoint, and the Copilot agents, which the
official C# MCP SDK serves.

Bluesky's own SDK is TypeScript, which doesn't weigh much: Jetstream is JSON
over a WebSocket, and Bluesky's API is plain HTTP.

Tests use xUnit v3 on Microsoft.Testing.Platform (`dotnet test --solution
Social.slnx`). The runtime image is the chiseled ASP.NET one: no shell or
package manager, and a non-root user. The image also carries the embedding
model that scores the feed's posts, which the build fetches and checks by
hash (see [listening.md](listening.md#the-model)), and the Social Desk's
pages, which a Node stage of the build type-checks and bundles from
`src/desk/` (see [social-desk.md](social-desk.md)).

## Deploy

`.github/workflows/build-deploy.yml` does everything:

- **Every pull request that changes the service** is tested, and its image is
  built, so a Dockerfile that won't build fails before merge. Nothing is pushed
  or deployed.
- **A push to `main` that changes the service** builds the image, pushes it to
  `ghcr.io/projecteuthyna/social`, tagged with the commit, and updates the
  `social` Container App to it in the `production` environment. The job then
  waits until `/healthz` reports the new commit, and fails if it doesn't within
  five minutes.

"Changes the service" means a path under `src/`, `tests/`, `scripts/` or `design-system/`, the Dockerfile,
the build settings (`global.json`, `Directory.Build.props`, `Social.slnx`,
`.dockerignore`), or the workflow itself. A change to docs alone runs nothing.
To redeploy without a change, run the workflow by hand from `main`.

The image must be **public** on ghcr.io. The Container App pulls it without
credentials, because pulling a private package would need a registry token,
and nothing here uses secrets.

The app runs **exactly one replica, always on** (`--min-replicas 1
--max-replicas 1`), set by the deploy so it lives in code. Scaling to zero cost
a 30-second cold start, and the service holds a live connection to
Bluesky's Jetstream (see [listening.md](listening.md)), which stops when no replica runs. One replica, not more,
because one consumer of that stream is what we want.

The deploy also hands the app its posting settings, from the `production`
environment's variables: the key vault's address and the name of each
account's secret (see [posting.md](posting.md)), and who the Euthyna Feed
shows its posts to (see [listening.md](listening.md)). It prints how many
were given, never what they are.

The workflow's logs are public. Its steps print states and the public address,
and `az` runs with `--output none` so the app's configuration isn't printed.

## Endpoints

- `GET /healthz`: `{"status": "ok", "version": "<commit>"}`.
- `GET /`: what the service is, and its version.
- `/mcp`: the Euthyna Social MCP server, for the Copilot agents. See
  [mcp-server.md](mcp-server.md).
- `GET /.well-known/oauth-protected-resource/mcp`: the MCP server's
  protected-resource metadata, which a 401 from `/mcp` points to.

- `/desk/`: the Social Desk, the pages for people, and `/desk/api`, what
  they ask the service for. See [social-desk.md](social-desk.md).

`/healthz`, `/` and the desk's pages are open; everything else that touches Euthyna's data
needs a token.

## The database

The service keeps what it has to remember in Postgres, in the `social`
database, signing in as its managed identity with an Entra token. It makes
and changes its own tables when it starts. The first table is the outbox's;
see [posting.md](posting.md). The tests that need a database run against a
Postgres 17 service in the workflow, and are skipped where there isn't one.

## Reading Euthyna's data

The service reads the record only through Project Euthyna's public API, never
its databases. What it needs and the API lacks becomes a new API endpoint. Calls
usually take well under a second, but while the API or the engine is being
deployed they can take many seconds or time out, so the client allows 40
seconds an attempt and retries. The tools spread their calls over a few at a
time.
