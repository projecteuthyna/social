# The service and how it deploys

Decided 2026-12-08.

## TypeScript on Node

The platform is written in TypeScript and runs on Node 24, the current LTS.
Bluesky's official SDK and the reference MCP SDK are both TypeScript, and the
platform's core work is talking to Bluesky and serving tools to agents. The
website is TypeScript already.

Node runs the TypeScript directly by stripping its types, so there is no build
step: the image holds the source as committed, and `tsc` only checks types. The
code is limited to syntax that can be erased (`erasableSyntaxOnly`): no enums,
no namespaces, no parameter properties.

## Deploy

`.github/workflows/build-deploy.yml` does everything:

- **Every pull request** is type-checked and tested, and its image is built, so
  a Dockerfile that won't build fails before merge. Nothing is pushed or
  deployed.
- **A push to `main`** builds the image, pushes it to
  `ghcr.io/projecteuthyna/social`, tagged with the commit, and updates the
  `social` Container App to it in the `production` environment. The job then
  waits until `/healthz` reports the new commit, and fails if it doesn't within
  five minutes.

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
