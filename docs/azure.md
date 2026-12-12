# Azure resources

These resources have been created for this repository's work. All of them are
in resource group `rg-euthyna-social`, in `westus2`.

| Resource | As created |
|---|---|
| Log Analytics workspace `log-euthyna-social` | 30-day retention |
| Container Apps environment `euthyna-social-env` | Logs to `log-euthyna-social` |
| Container App `social` | External ingress on port 8080, at `social.whitewave-c5d00cd8.westus2.azurecontainerapps.io`. 0.25 vCPU, 0.5 GiB. Created with 0 to 1 replicas and a placeholder image; the deploy now sets exactly one replica, always on, and the service's image (see [design/service-and-deploy.md](design/service-and-deploy.md)). `mi-social` is attached, and its client ID is in the `AZURE_CLIENT_ID` environment variable. |
| Postgres Flexible Server `euthyna-social-pg` | Postgres 17, B1ms, 32 GB. Entra sign-in only. The firewall admits Azure services. Database `social`, where the service keeps its outbox, the follow list and the feed's entries. |
| Storage account `euthynasocial` | Shared keys disabled, no public blob access. Container `jetstream`, where the service writes the archive of posts (see [design/listening.md](design/listening.md)) and a lifecycle rule deletes blobs 7 days after they are created. |
| Managed identity `mi-social` | For a running service |
| Managed identity `mi-social-deploy` | For deploys from GitHub Actions |

## Grants

**`mi-social`:**
- Storage Blob Data Contributor on `euthynasocial`.
- A Postgres role, `mi-social`, with USAGE and CREATE on the `public` schema
  of `social`.

- Read on the secrets in the key vault that hold the social platforms'
  credentials, and write on the one that is refreshed. Nothing else in the
  vault.
- The app role `ShareImages.Write` (role ID
  `85bac7f5-418d-438b-97a2-95dc1fe9a201`) on the site API's app registration,
  `3603601c-b425-4f0a-bfd6-19226a85e0ec`, for the image endpoints.

**`mi-social-deploy`:**
- Container Apps Contributor on the resource group.
- Managed Identity Operator on `mi-social`.
- Postgres Entra admin on `euthyna-social-pg`, and owner of `social`.
- A federated credential trusting this repository's `production` environment.

## From a session

What Ed's Claude Code sessions can reach directly. A session holds no Azure
credential: the cloud environment the session runs in signs each request, as
the service principal `agent-ed`, on its way out. Each row is a grant Frank
made. Anything not listed can't be reached from a session, and is a request
to Frank.

| Resource | Access | Since |
|---|---|---|
| Container `jetstream` in `euthynasocial` | List and read. `agent-ed` holds Storage Blob Data Reader on that container only. | 2026-12-12 |

To use it, send plain HTTPS requests to
`https://euthynasocial.blob.core.windows.net/jetstream`, with no
`Authorization` header and with the header `x-ms-version: 2023-11-03`. The
answers are Azure Blob Storage's REST API: a listing
(`?restype=container&comp=list`) is XML, and a blob is its bytes.

- **Azure's libraries and the `az` CLI can't sign in** from a session, since
  there is nothing in it to sign in with. Use HTTP requests.
- **Writes and deletes are refused.**
- **The service doesn't use this.** It reaches storage as `mi-social`. This
  access is for looking at what the service stored.
- **What is read stays out of the repository and workflow logs**, like
  everything else we collect from social media.

Checked from a session on 2026-12-12: a listing answered 200 and a write
answered 403. The container was empty, so reading a blob is untried.

## Entra ID

| App registration | Client ID |
|---|---|
| `euthyna-social-mcp`, the resource for an MCP server. Scope `access_as_user`; app roles `Social.Read`, `Social.Images.Write` (role ID `8d248902-2a7a-471e-ac14-0e80ed314a07`) and `Social.Posts.Write` (role ID `2e9f9583-b83a-45e7-afea-b3adc67437e1`), one of which a principal must hold to get a token. The account the Copilot agents sign in with holds all three. | `636c4e39-a881-447f-aff0-4f17b887913c` |
| `euthyna-social-mcp-client`, a public client for MCP clients | `0b188d53-6c89-4e94-b073-9e15b72156de` |

Tenant: `396b8025-479d-428b-9ff5-19ab1b5d7648`.

## GitHub environment `production`

Only `main` can deploy to it.

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID` | `c380ec37-724c-4f44-a100-aafc0cdbef9c` (`mi-social-deploy`) |
| `AZURE_TENANT_ID` | `396b8025-479d-428b-9ff5-19ab1b5d7648` |
| `AZURE_SUBSCRIPTION_ID` | `a7987d0b-cd01-4cc6-9adb-25aabb0663ea` |
| `AZURE_RESOURCE_GROUP` | `rg-euthyna-social` |
| `CONTAINER_APP` | `social` |

For posting, four more variables say where the platforms' credentials are
kept. Their values are not in this repository. The deploy hands them to the
Container App as settings, and skips any that isn't set.

| Variable | Value |
|---|---|
| `POSTING_VAULT` | The key vault's address, `https://<name>.vault.azure.net/`. |
| `POSTING_SECRET_BLUESKY` | The name of the secret holding the Bluesky app password. |
| `POSTING_SECRET_FACEBOOK` | The name of the secret holding the Facebook token. |
| `POSTING_SECRET_THREADS` | The name of the secret holding the Threads token. |

For the Euthyna Feed, one more, handed over the same way:

| Variable | Value |
|---|---|
| `FEED_VIEWERS` | The Bluesky accounts the feed shows its posts to: handles or DIDs, separated by commas. Without it the feed shows nobody any posts. |

Actions logs are kept for 7 days.
