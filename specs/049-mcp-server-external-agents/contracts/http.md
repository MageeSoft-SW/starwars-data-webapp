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

All of steps 1–5 are `McpRequestGuard` and run **before** authentication, so a refused request never reaches the client lookup, a tool or OpenAI.

1. **Path classification.** A request is `internal` when both hold: the socket address is in `Settings.McpInternalNetworks` (the `swdata-mcp` subnet; loopback too in Development), and it carries no Cloudflare header (`Cf-Ray`, `Cf-Connecting-IP`). Anything that came through the tunnel is `public`, even when cloudflared sits on an internal network.
   - The client IP is `Cf-Connecting-IP` on the public path, else the socket address.
   - ASP.NET forwarded-header processing is off for mcpserver (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=false`), so `X-Forwarded-For` cannot change the classification.
2. **Pre-auth IP block.** After 20 failed authentications per IP in a minute, the IP gets 10 minutes of 429.
3. **Request guards.** `Origin` must be absent or allowlisted, else 403. The body must be ≤ 64 KB, else 413.
4. **Cloudflare Access check** (public path only). `Cf-Access-Jwt-Assertion` must verify against `https://<team>/cdn-cgi/access/certs` (RS256, issuer `https://<team>`, `aud = Settings.McpCloudflareAccessAud`), else 401. If the team or AUD is not configured, the check fails closed.
5. **Envelope read.** The JSON-RPC method, tool name and argument *shapes* are recorded for the audit row.
6. **API key authentication.** `Authorization: Bearer swd_mcp_<keyId>_<secret>`, else 401.
7. **Per-client rate limiter.** Over the limit gets 429.
8. **MCP SDK.** Request filters run:
   - `ListToolsFilters` hides the tools outside the client's scopes;
   - `CallToolFilters` does the scope check, the semantic caps, the 15 s timeout and the 256 KB result cap, and records the outcome.

   Then the tool runs. After the response, one audit row is written, fire-and-forget.

### Responses

| Situation | HTTP | Headers | Body |
| --- | --- | --- | --- |
| Missing, invalid, expired or revoked key; bad Access JWT | 401 | `WWW-Authenticate: Bearer` | empty |
| Pre-auth IP block | 429 | `Retry-After` | empty |
| `Origin` not allowed | 403 | | empty |
| Body over 64 KB | 413 | | empty |
| Per-minute or per-day client limit | 429 | `Retry-After` | `{"error":"rate_limited","limit":"callsPerMinute","retryAfterSeconds":12}` |
| `tools/call` to a tool outside the client's scopes | 200 | | JSON-RPC error `-32600` (InvalidRequest), message `insufficient_scope: '<tool>' requires scope <scope>.` The tool does not run. |
| Semantic cap reached | 200 | | a tool result with `isError: true` (see mcp-tools.md) |
| Tool timeout (15 s) | 200 | | a tool result with `isError: true`, `{"error":"timeout","seconds":15}` |
| Result over 256 KB | 200 | | a tool result with `isError: true`, `{"error":"result_too_large","maxBytes":262144,"hint":"Narrow the query…"}` |
| Tool exception | 200 | | a tool result with `isError: true` and a generic message; the detail goes only to logs |
| Unsupported protocol version | 400 | | JSON-RPC `-32022`, as the SDK returns it |

**Telemetry.** The `StarWarsData.Mcp` meter emits:

- counters `starwars.mcp.calls{tool,outcome,path}`, `starwars.mcp.denied{reason}`, `starwars.mcp.ratelimited{limit}` and `starwars.mcp.embeddings`;
- histogram `starwars.mcp.duration{tool}`.

**Headers in logs.** The `Authorization` and `Cf-Access-*` headers are never logged. McpServer has no HTTP request logging, and the OpenTelemetry ASP.NET instrumentation does not record request headers. Adding either needs header redaction first.

## ApiService (ADR-017)

| Situation | HTTP | Body |
| --- | --- | --- |
| Missing or wrong `X-Internal-Token` | 401 | empty |
| Valid token | unchanged behaviour | |

**Header.** The token is sent as `X-Internal-Token: <Settings.InternalApiToken>`. The Frontend's `UserIdDelegatingHandler` sends it on the `StarWarsData` HttpClient.

**Identity.** `X-User-Id` and `X-User-Roles` are read only through `IInternalCaller` once the token has been accepted.
