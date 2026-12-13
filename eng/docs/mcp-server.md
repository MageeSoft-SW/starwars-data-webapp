# MCP server for external agents — operator guide

**Decision:** [ADR-016](../adr/016-public-mcp-server-for-external-agents.md) · **Spec:** [specs/049](../../specs/049-mcp-server-external-agents/spec.md) · **Contracts:** [tools](../../specs/049-mcp-server-external-agents/contracts/mcp-tools.md), [HTTP](../../specs/049-mcp-server-external-agents/contracts/http.md)

`StarWarsData.McpServer` (Aspire resource `mcpserver`, image `ghcr.io/mageesoft-sw/starwars-data/mcpserver`, like the other images) serves the agents' 11 read-only data tools at `POST /mcp`. It speaks MCP 2026-07-28 statelessly and still answers legacy `initialize`.

**There is no anonymous access.** Every request needs an owner-issued API key. Requests arriving through Cloudflare also need a Cloudflare Access service token.

## Secrets and settings

All of these come from the deploy host's `.env`, filled from 1Password. None of them is in the published template.

**Masters in 1Password** (Unraid vault, tag `swdata`):

- `swdata - internal api token`
- `swdata - mcp key pepper`
- one `swdata - mcp key - <client-id>` per issued key, e.g. `swdata - mcp key - openclaw-swdata`

**Writing to the vault.** Use 1Password Connect on Tower (`http://192.168.1.102:8099`) with the **tower-dev** Connect token (read/write; `OP_CONNECT_TOKEN` on the dev machine).

- The OpenClaw `connect-token` is read-only.
- The Unraid service accounts are shared with the agents and are often rate-limited.

| Variable | Used by | Required | Purpose |
| --- | --- | --- | --- |
| `MCP_KEY_PEPPER` | mcpserver (and Admin, once the key page ships) | yes — compose refuses to start | HMAC pepper for key hashes. Changing it invalidates every key. |
| `MCP_INTERNAL_NETWORK` | mcpserver | for on-host clients | CIDR of the `swdata-mcp` Docker network, e.g. `172.16.49.0/24`. Callers from it skip the Access check; the key is still required. |
| `MCP_CF_ACCESS_TEAM_DOMAIN` | mcpserver | for the public route | e.g. `myteam.cloudflareaccess.com` |
| `MCP_CF_ACCESS_AUD` | mcpserver | for the public route | AUD tag of the Access application on `/mcp` |
| `INTERNAL_API_TOKEN` | apiservice, frontend | yes | [ADR-017](../adr/017-internal-api-service-token.md) service token (not used by mcpserver) |

Limits live in `Settings` and can be overridden with `Settings__…` env vars:

| Setting | Default |
| --- | --- |
| `McpDefaultCallsPerMinute` | 60 |
| `McpDefaultCallsPerDay` | 2000 |
| `McpDefaultSemanticPerDay` | 200 |
| `McpGlobalEmbeddingsPerDay` | 2000 |
| `McpKeyLifetimeDays` | 90 |
| `McpAuditRetentionDays` | 90 |
| `McpAllowedOrigins` | empty |

A client row can override the per-client limits.

## One-time host setup (Tower)

```bash
# Network shared with on-host MCP clients. A fixed subnet lets MCP_INTERNAL_NETWORK match it.
docker network create --subnet 172.16.49.0/24 swdata-mcp
```

The generated compose attaches `mcpserver` to `swdata-mcp`, declared as external, and publishes **no host port**. Attach the OpenClaw gateway container to the same network in its own compose:

```yaml
networks: { swdata-mcp: { external: true } }
```

OpenClaw then reaches `http://mcpserver:${MCPSERVER_PORT}/mcp`.

## Issue, rotate, revoke keys

**Interim, until the Admin `/mcp-clients` page ships** (spec 049 T033, blocked on spec open question Q1): run [eng/scripts/mcp-clients.js](../scripts/mcp-clients.js) with mongosh against the target database. The pepper must equal the server's.

```bash
# On Tower, from a container that has mongosh (e.g. the Mongo container) — values from the host .env.
MCP_KEY_PEPPER=... MCP_ACTION=create MCP_CLIENT_ID=openclaw-swdata \
MCP_SCOPES="swdata:kg.read,swdata:search.semantic" \
  mongosh "$MONGO_URI/starwars-prod?authSource=admin" --quiet eng/scripts/mcp-clients.js
```

The key (`swd_mcp_<keyId>_<secret>`) is printed **once**. Store it in 1Password; only its HMAC is stored in `admin.mcp_clients`.

| Action | Command | Effect |
| --- | --- | --- |
| Rotate | `MCP_ACTION=rotate` | Issues a new key and returns `MCP_CLIENT_ID`. The old key stops within 60 s. |
| Revoke | `MCP_ACTION=revoke` | Revoked within 60 s. |
| List | `MCP_ACTION=list` | Shows clients without key material. |

**Scopes:**

- `swdata:kg.read`: the 10 tools that cost nothing.
- `swdata:search.semantic`: `semantic_search`, one OpenAI embedding per call.

Optional per-client default continuity: set `MCP_DEFAULT_CONTINUITY=Canon|Legends`. It is applied with the ADR-013 clamp.

## Public route (Cloudflare)

1. **Tunnel ingress.** Place this before the `swdata.ai` frontend rule: `hostname: swdata.ai`, `path: ^/mcp`, `service: http://mcpserver:<port>`. The fallback is a dedicated `mcp.swdata.ai`.
2. **Zero Trust Access.** Create a self-hosted application for `swdata.ai/mcp`, with one policy: **Service Auth** → Service Token. Issue one service token per external client.
3. **McpServer settings.** Set `MCP_CF_ACCESS_TEAM_DOMAIN` and `MCP_CF_ACCESS_AUD`. Without them, every public request is refused, because the server fails closed.

**What a public client sends:**

```
Authorization: Bearer swd_mcp_…
CF-Access-Client-Id: …
CF-Access-Client-Secret: …
```

McpServer validates the `Cf-Access-Jwt-Assertion` that Cloudflare adds. Anything carrying Cloudflare headers is treated as public, even when it arrives from the internal network.

## Connect a client

**OpenClaw on Tower** (`apps/OpenClaw/openclaw.json` in the unraid repo):

```jsonc
"mcp": { "servers": { "swdata": {
  "url": "http://mcpserver:<MCPSERVER_PORT>/mcp",   // the value in the host .env
  "transport": "streamable-http",
  "headers": { "Authorization": "Bearer ${SWDATA_MCP_TOKEN}" }
}}}
```

**MCP Inspector or another SDK client:** use Streamable HTTP, the URL above (or the public one), and the same headers.

## Observe

**Meter `StarWarsData.Mcp`** (Aspire dashboard):

- `starwars.mcp.calls{tool,outcome,path}`
- `starwars.mcp.denied{reason}` — reasons are `api_key`, `cloudflare_access`, `scope`, `origin`, `ip_blocked`, `too_large`
- `starwars.mcp.ratelimited{limit}`
- `starwars.mcp.embeddings`
- `starwars.mcp.duration{tool}`

**`admin.mcp_audit`:** one metadata-only row per authenticated request, TTL 90 days.

```js
db.getCollection("admin.mcp_audit").aggregate([
  { $match: { at: { $gte: ISODate("2026-12-01") } } },
  { $group: { _id: { client: "$clientId", tool: "$tool", outcome: "$outcome" }, n: { $sum: 1 }, p50: { $median: { input: "$durationMs", method: "approximate" } } } },
  { $sort: { n: -1 } },
])
```

The rows hold argument names and value lengths only. Never add argument values, results, IPs or end-user ids: the same rule as `chat.copilot_traces`, enforced by `McpLimitsAndAuditTests.Audit_rows_hold_argument_shapes_never_values`.

## Changing a tool

The MCP tools **are** the agents' tools (`AgentToolCatalog.BuildMcpTools`). So a change to a shared tool's name, description or parameters changes the external contract.

`McpToolContractTests` fails until you regenerate `specs/049-mcp-server-external-agents/contracts/mcp-tools.snapshot.json` (`UPDATE_MCP_SNAPSHOT=1`) and review the diff.
