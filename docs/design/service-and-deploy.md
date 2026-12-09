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
package manager, and a non-root user.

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

"Changes the service" means a path under `src/` or `tests/`, the Dockerfile,
the build settings (`global.json`, `Directory.Build.props`, `Social.slnx`,
`.dockerignore`), or the workflow itself. A change to docs alone runs nothing.
To redeploy without a change, run the workflow by hand from `main`.

The image must be **public** on ghcr.io. The Container App pulls it without
credentials, because pulling a private package would need a registry token,
and nothing here uses secrets.

The app runs **exactly one replica, always on** (`--min-replicas 1
--max-replicas 1`), set by the deploy so it lives in code. Scaling to zero cost
a 30-second cold start, and the service is going to hold a live connection to
Bluesky's Jetstream, which stops when no replica runs. One replica, not more,
because one consumer of that stream is what we want.

The workflow's logs are public. Its steps print states and the public address,
and `az` runs with `--output none` so the app's configuration isn't printed.

## Endpoints

- `GET /healthz`: `{"status": "ok", "version": "<commit>"}`.
- `GET /`: what the service is, and its version.
- `/mcp`: the social MCP server, for the Copilot agents. Streamable HTTP,
  stateless. Callers need an Entra ID token; see
  [commissioning.md](commissioning.md#access).
- `GET /.well-known/oauth-protected-resource/mcp`: the MCP server's
  protected-resource metadata, which a 401 from `/mcp` points to.

`/healthz` and `/` are open; everything else that touches Euthyna's data
needs a token.

## Reading Euthyna's data

The service reads the record only through Project Euthyna's public API, never
its databases. What it needs and the API lacks becomes a new API endpoint. The
API can be slow (a few seconds a call, and now and then a gateway timeout), so
its client allows 40 seconds an attempt and retries, and the tools spread
their calls over a few at a time.
