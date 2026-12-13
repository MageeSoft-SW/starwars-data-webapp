# Data model: MCP server for external agents

**Spec**: [spec.md](spec.md)

Two new collections sit in the existing `admin.*` namespace. Their names go in the `Collections` class in `src/StarWarsData.Models/Settings.cs`, next to `JobToggles` and `SpendDaily` (as `McpClients` and `McpAudit`). They are created by a migration, `src/StarWarsData.MongoDbMigrations/migrations/0026-create-mcp-clients-and-audit.js`, which is idempotent and recorded in `migrations` per ADR-005.

The **Admin app** writes `admin.mcp_clients`. **McpServer** reads it, and updates only `lastUsedAt`. McpServer writes `admin.mcp_audit`, and the Admin page reads it for usage figures.

## `admin.mcp_clients`

```jsonc
{
  "_id": "openclaw-swdata",            // client id: lower-kebab, unique, chosen at creation
  "name": "OpenClaw swdata agent",
  "owner": "site-owner",               // free text; never an end-user id
  "keyId": "k7Qp2x",                   // 6 base62 chars, unique; second segment of the key
  "keyHash": "base64(HMAC-SHA256(pepper, secret))",
  "keyCreatedAt": "2026-12-20T10:00:00Z",
  "expiresAt": "2027-03-20T10:00:00Z", // default keyCreatedAt + 90 days; required
  "revokedAt": null,
  "scopes": ["swdata:kg.read", "swdata:search.semantic"],
  "defaultContinuity": null,           // null | "Canon" | "Legends"
  "limits": {                          // every field optional; null = default below
    "callsPerMinute": null,
    "callsPerDay": null,
    "semanticPerDay": null
  },
  "createdAt": "2026-12-20T10:00:00Z",
  "updatedAt": "2026-12-20T10:00:00Z",
  "lastUsedAt": "2026-12-21T08:12:00Z" // written at most once per minute per client
}
```

**Key format:** `swd_mcp_<keyId>_<secret>`, where the secret is 32 random bytes in base62 (43 characters).

- Only `keyId` and `keyHash` are stored.
- The pepper is the deploy host's `MCP_KEY_PEPPER` (compose `${MCP_KEY_PEPPER:?}`), given to McpServer and, once the key page ships, Admin. Interim issuance: `eng/scripts/mcp-clients.js` with the same pepper.
- Rotating the key replaces `keyId`, `keyHash`, `keyCreatedAt` and `expiresAt` in one update. The old key stops working within the 60 s cache window.

**Indexes:**

- `{ keyId: 1 }`, unique.
- `{ revokedAt: 1, expiresAt: 1 }`, for the Admin list filter.

**Default limits:**

| Field | Default | Enforced by |
| --- | --- | --- |
| `callsPerMinute` | 60 | token-bucket partition per `client_id` |
| `callsPerDay` | 2,000 | fixed window, resets at 00:00 UTC |
| `semanticPerDay` | 200 | counter per client, resets at 00:00 UTC |
| global embeddings per day | 2,000 | `Settings.McpGlobalEmbeddingsPerDay`; rebuilt at startup from today's audit rows |
| failed authentication per IP | 20 per minute, then a 10-minute block | pre-auth limiter partitioned by client IP |

The `Settings` additions:

- `McpDefaultCallsPerMinute`, `McpDefaultCallsPerDay`, `McpDefaultSemanticPerDay`;
- `McpGlobalEmbeddingsPerDay`;
- `McpKeyLifetimeDays` (90);
- `McpAuditRetentionDays` (90);
- `McpAllowedOrigins` (empty);
- `McpInternalNetworks` (CIDRs);
- `McpCloudflareAccessTeamDomain`, `McpCloudflareAccessAud`.

## `admin.mcp_audit`

One row per MCP request: `server/discover`, `tools/list` and `tools/call`. Requests refused before authentication only increment the `starwars.mcp.denied` counter; they write no row, so a flood can't fill the collection.

```jsonc
{
  "_id": ObjectId,
  "at": "2026-12-21T08:12:03.120Z",
  "expiresAt": "2027-03-21T08:12:03.120Z", // TTL anchor (at + McpAuditRetentionDays)
  "clientId": "openclaw-swdata",           // service identity, never an end-user id
  "path": "internal",                      // "internal" | "public"
  "method": "tools/call",
  "tool": "get_relationships",             // null for non-call methods
  "args": [                                // names + value shape only, NEVER values
    { "name": "entityId", "kind": "number" },
    { "name": "mode", "kind": "string", "length": 7 },
    { "name": "labels", "kind": "array", "count": 2 }
  ],
  "resultCount": 14,                       // items in the main result list, when known
  "outcome": "ok",                         // ok | error | denied_scope | rate_limited | semantic_paused | timeout | too_large
  "errorCode": null,
  "durationMs": 184,
  "protocolVersion": "2026-07-28",
  "clientName": "openclaw",                // from _meta clientInfo, ≤ 64 chars
  "clientVersion": "2026.12.10"
}
```

**Indexes:**

- `{ expiresAt: 1 }` with `expireAfterSeconds: 0`, the TTL;
- `{ clientId: 1, at: -1 }`, for the Admin usage view;
- `{ tool: 1, outcome: 1, at: -1 }`, which also serves the global-cap rebuild query (`tool: "semantic_search"`, `outcome: "ok"`, `at >= today`).

**Privacy rule.** This is the same rule as `chat.copilot_traces`.

- No argument values, no result content, no IP address, and no end-user identifier.
- `clientName` and `clientVersion` are truncated, and are kept only when they match `^[A-Za-z0-9._ -]{1,64}$`.
- A Unit test sends a canary string as a `query` and asserts it appears in no stored field.

## Claims produced by authentication

| Claim | Source |
| --- | --- |
| `client_id` | `_id` |
| `scope` | one claim per entry in `scopes` |
| `default_continuity` | `defaultContinuity`, when set |
| `mcp_path` | `internal` or `public`, decided from the remote address and `Settings.McpInternalNetworks` |

`McpClientToolFilterContext` reads `default_continuity`. The rate limiter partitions on `client_id`.
