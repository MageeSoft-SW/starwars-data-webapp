# Contract: HTTP surface

**Spec**: [../spec.md](../spec.md)

## McpServer

| Method and path | Purpose |
| --- | --- |
| `POST /mcp` | MCP Streamable HTTP, stateless (2026-07-28, plus legacy `initialize`) |
| `GET /mcp`, `DELETE /mcp` | 405, which the SDK returns in stateless mode |
| `GET /health`, `GET /alive` | ServiceDefaults, Development only |

Nothing else is mapped. There is no `/.well-known/oauth-protected-resource` until the OAuth scheme lands (ADR-016 §5).

### Request pipeline, in order

1. **Forwarded headers.** `CF-Connecting-IP` is honoured only when the remote address is in the tunnel's network (`Settings.McpInternalNetworks` lists the networks that are trusted).
2. **Path classification.** A request is `internal` when the remote address is in `McpInternalNetworks` (the `swdata-mcp` Docker network subnet) and the request didn't come through the tunnel. Otherwise it is `public`.
3. **Pre-auth IP limiter.** Applies to failures only: 20 failed authentications per IP per minute, then 10 minutes of 429.
4. **Request guards.** `Origin` must be absent or allowlisted, else 403. The body must be ≤ 64 KB, else 413.
5. **Cloudflare Access check** (public path only). `Cf-Access-Jwt-Assertion` must verify against `https://<team>.cloudflareaccess.com/cdn-cgi/access/certs` with `aud = Settings.McpCloudflareAccessAud`, else 401.
6. **API key authentication.** `Authorization: Bearer swd_mcp_<keyId>_<secret>`, else 401.
7. **Per-client rate limiter.** Over the limit gets 429.
8. **MCP SDK.** Request filters run: the `ListToolsFilters` scope filter, then the `CallToolFilters` scope check, semantic cap, timeout and audit. Then the tool runs.

### Responses

| Situation | HTTP | Headers | Body |
| --- | --- | --- | --- |
| Missing, invalid, expired or revoked key; bad Access JWT | 401 | `WWW-Authenticate: Bearer` | empty |
| Pre-auth IP block | 429 | `Retry-After` | empty |
| `Origin` not allowed | 403 | | empty |
| Body over 64 KB | 413 | | empty |
| Per-minute or per-day client limit | 429 | `Retry-After` | `{"error":"rate_limited","limit":"callsPerMinute","retryAfterSeconds":12}` |
| `tools/call` to a tool outside the client's scopes | 403 | `WWW-Authenticate: Bearer error="insufficient_scope", scope="swdata:search.semantic"` | JSON-RPC error with message `"insufficient_scope"`. The code is implementation-defined; the build pins it in the contract test. |
| Semantic cap reached | 200 | | a tool result with `isError: true` (see mcp-tools.md) |
| Tool timeout (15 s) | 200 | | a tool result with `isError: true`, `{"error":"timeout"}` |
| Tool exception | 200 | | a tool result with `isError: true` and a generic message; the detail goes only to logs |
| Unsupported protocol version | 400 | | JSON-RPC `-32022`, as the SDK returns it |

**Telemetry.** The `StarWarsData.Mcp` meter emits:

- counters `starwars.mcp.calls{tool,outcome,path}`, `starwars.mcp.denied{reason}`, `starwars.mcp.ratelimited{limit}` and `starwars.mcp.embeddings`;
- histogram `starwars.mcp.duration{tool}`.

The `Authorization` and `Cf-Access-*` headers are redacted in HTTP logging and in traces.

## ApiService (ADR-017)

| Situation | HTTP | Body |
| --- | --- | --- |
| Missing or wrong `X-Internal-Token` | 401 | empty |
| Valid token | unchanged behaviour | |

**Header.** The token is sent as `X-Internal-Token: <Settings.InternalApiToken>`. The Frontend's `UserIdDelegatingHandler` sends it on the `StarWarsData` HttpClient.

**Identity.** `X-User-Id` and `X-User-Roles` are read only through `IInternalCaller` once the token has been accepted.
