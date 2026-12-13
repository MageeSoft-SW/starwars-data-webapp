# ADR-016: Public MCP Server for External Agents

**Status:** Accepted — 2026-12-13; implemented on branch `049-mcp-server-external-agents` (`src/StarWarsData.McpServer`, spec 049). Key issuance is the interim `eng/scripts/mcp-clients.js` until the Admin page ships (spec 049 Q1).
**Date:** 2026-12-12
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-001 Internal API Authentication](001-internal-api-auth.md), [ADR-009 Public Read-Only Corpus-Stats Surface](009-public-readonly-corpus-stats-surface.md), [ADR-013 Consolidated Agent Tool Surface](013-consolidated-agent-tool-surface.md), [ADR-014 Agent Pre/Post Hooks and Output Guardrails](014-agent-pre-post-hooks-and-output-guardrails.md), [ADR-017 Internal API Service Token](017-internal-api-service-token.md), [Design-049 MCP Server for External Agents](../../specs/049-mcp-server-external-agents/spec.md)

## Context

swdata's knowledge — the deterministic knowledge graph (`kg.nodes` / `kg.edges`), article chunks with embeddings (`search.chunks`), and the galaxy map (`galaxy.years`) — is reachable today only through the two AG-UI streams on ApiService (`/kernel/stream`, `/copilot/stream`). Those streams run swdata's own LLM agents and are called server-side by the Blazor Frontend. The tools are already `AIFunction`s built in one place (`AgentToolCatalog`, [ADR-013](013-consolidated-agent-tool-surface.md)).

The site owner runs an OpenClaw agent (`swdata`, on the same Unraid host as swdata) that should answer Star Wars questions from swdata's data rather than from web search or a local repo checkout. More external agents may follow. They need a machine interface that:

- exposes the data, not swdata's chat agents;
- is authenticated, with no anonymous or free usage;
- costs swdata nothing in chat tokens, and only bounded embedding spend;
- speaks the current Model Context Protocol revision, **2026-07-28**. That revision is stateless: no `initialize` handshake, no `Mcp-Session-Id`, `server/discover` is mandatory, and protocol version and capabilities travel in each request's `_meta`.

Two facts about the existing system shape the decision:

1. **ApiService has no authentication.** It trusts `X-User-Id` / `X-User-Roles`, and is published on the LAN at port 9080 ([ADR-017](017-internal-api-service-token.md)). It also hosts admin, chat-history and BYOK endpoints. Any public route that lands on that process inherits all of that.
2. **Turn-level guardrails don't run on direct tool calls** ([ADR-014](014-agent-pre-post-hooks-and-output-guardrails.md)). The tool-call budget, the per-tool limits, the repeat cache, the topic classifier and the output guardrails all need an `AgentTurnState` / agent run. A direct tool call has neither. Tool-level protections do still apply: continuity clamping, `MongoSafe.Sanitize`, argument clamps and `ToolArgumentCoercion`.

### Options considered

- **Interface:** MCP tools, A2A (delegate a whole question to the Ask agent), or a bespoke REST API.
- **Hosting:** inside ApiService (`MapMcp` next to `MapAGUIServer`), or a new McpServer service.
- **Authentication:**
  - per-client API keys;
  - MCP OAuth 2.1 with Keycloak (`auth.magaoidh.pro`, realm `starwars-data`) as the authorization server;
  - mTLS;
  - network isolation only.
- **Exposure:** internal Docker network only, or public behind Cloudflare.

## Decision

**swdata exposes its read-only data tools to external agents through a new, separate, stateless MCP server (`StarWarsData.McpServer`). Callers authenticate with per-client API keys issued by the site owner. The public route `swdata.ai/mcp` is additionally gated at the edge by a Cloudflare Access service token. On-host agents, OpenClaw included, use an internal Docker network instead of the public route.**

### 1. Interface: MCP tools, not A2A

The caller's LLM does the reasoning and calls swdata's tools. As a result:

- swdata pays no chat tokens;
- the surface is deterministic, schema-described and auditable per call;
- it fits OpenClaw's synchronous `mcp.servers` client.

A2A — delegating a question to the Ask agent — is deferred. It costs two LLMs per question, needs Ask's whole guardrail stack, and OpenClaw's A2A outbound is asynchronous and message-based.

### 2. Hosting: a separate service

`src/StarWarsData.McpServer` is a minimal ASP.NET Core host using ServiceDefaults, added to the AppHost as resource `mcpserver`.

- **Dependencies:** it references MongoDB and gets the OpenAI key **for embeddings only**. No chat model is configured.
- **It never calls ApiService.** It builds the `StarWarsData.Services` toolkits in-process.
- **Endpoints:** only `POST /mcp`, plus the ServiceDefaults health endpoints.
- **No LAN host port is published.**

### 3. Protocol

The server uses the official C# SDK, `ModelContextProtocol.AspNetCore` 2.4.1. That version implements 2026-07-28 and `server/discover`, and still answers a legacy `initialize`.

- **Configuration:** `AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)` and `MapMcp("/mcp").RequireAuthorization()`.
- **`ProtocolVersion` is left null,** so 2026-07-28 clients and older `initialize` clients (OpenClaw's fallback path) both work.
- **Capabilities:** tools only. There are no server-to-client requests.
- **`Origin` header:** a request carrying an `Origin` that isn't on an allowlist (empty by default) is rejected.
- **Limits:**
  - request body ≤ 64 KB;
  - each call runs under a 15 s timeout;
  - a result over 256 KB is replaced by an error result (`result_too_large`, with a hint to narrow the query); truncating JSON would hand the caller a partial answer that looks complete.
- **`ModelContextProtocol`** moves from 2.4.0 to 2.4.1 in every project that references it, so the versions stay aligned.

### 4. Tool surface

`AgentToolCatalog.BuildMcpTools(...)` returns the same 11 functions as `BuildCopilotTools`. Each is converted with `McpServerTool.Create(fn, new McpServerToolCreateOptions { ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true })`.

The 11 tools:

- `search_entities`, `get_entity_details`, `get_relationships`, `find_entities_by_year`, `get_galaxy_year`;
- `semantic_search`, `keyword_search`;
- `count_entities`, `top_connected_entities`, `count_by_year_range`, `describe_schema`.

Names, descriptions and parameters are the agent tools' own. MCP introduces no second copy of any tool's logic or wording.

**Excluded:**

| Tool | Reason |
| --- | --- |
| `render_*` | UI descriptors for swdata's own pages. |
| `load_skill` | swdata's internal prompt playbooks. |
| `search_pages`, `get_page` | The raw-pages fallback. A new surface stays KG-first (Principle VI). |
| `follow_path` | Feature-flagged off. |
| MongoDB `find` / `aggregate` / `count` | Generic database access; off by default per ADR-014. |

**Continuity.** An MCP caller has no site filter, so the toolkits are built once, as singletons, with an `McpClientToolFilterContext`. Like `HttpToolFilterContext`, it implements `IToolFilterContext` and reads the current request. Its continuity is the authenticated client's `default_continuity` claim, or none.

- With no default, the tool's `continuity` argument is the only scope.
- With a default, the client behaves exactly like a filtered site under ADR-013's clamp: lookups may widen with a note; every other tool keeps the default.

### 5. Authentication: per-client API keys

**Key format.** `swd_mcp_<keyId>_<secret>`, where the secret is 32 random bytes in base62.

**Storage.** Keys are stored in `admin.mcp_clients`:

- the key as `HMAC-SHA256(pepper, secret)`, where the pepper comes from the deploy host's `MCP_KEY_PEPPER` (compose `${MCP_KEY_PEPPER:?}`, never in the published template; Development falls back to a fixed local value);
- `scopes` and `limits`;
- an optional default continuity;
- `expiresAt` (default 90 days) and `revokedAt`.

**Authentication handler.** The ASP.NET Core `AuthenticationHandler` `McpApiKeyAuthenticationHandler` (scheme `McpApiKey`):

- does a constant-time hash compare;
- caches lookups for 60 s, which bounds how long a revocation takes to apply;
- emits the claims `client_id` and `scope`.

**Before any data work.** Authentication runs before any MongoDB read or OpenAI call.

- A 401 response carries `WWW-Authenticate: Bearer` and gives no reason.
- Failed attempts are throttled per IP.
- The `Authorization` header never reaches logs or traces: McpServer has no HTTP request logging and the OpenTelemetry ASP.NET instrumentation does not record request headers (adding either requires redaction first).

**Scopes.**

| Scope | Tools |
| --- | --- |
| `swdata:kg.read` | The 10 tools that cost nothing. |
| `swdata:search.semantic` | `semantic_search`, which costs one OpenAI embedding per call. |

- A `ListToolsFilters` request filter hides the tools a client isn't entitled to.
- A `CallToolFilters` filter refuses calls to those tools with a JSON-RPC error (`InvalidRequest`, message `insufficient_scope: …`) before the tool runs. HTTP 403 + `WWW-Authenticate: insufficient_scope` is the OAuth step-up signal, which only becomes meaningful with the OAuth scheme.

**Issuance.** Keys are issued, rotated and revoked only by the site owner, from an Admin page. The full key is shown once. There is no anonymous tier, no self-service sign-up and no trial key.

**Deviation from the spec.** The 2026-07-28 authorization section says HTTP servers SHOULD use OAuth 2.1 with Protected Resource Metadata (RFC 9728). Opaque API keys are a deliberate deviation (Principle I):

- the only client is a headless agent owned by the site owner;
- OAuth needs an interactive `openclaw mcp login`, refresh-token upkeep, and Keycloak audience and registration configuration.

The authentication layer is a policy scheme with a single claims and scope model. A Keycloak `JwtBearer` scheme can be added beside the key scheme later without touching tools, limits or audit. That scheme would be:

- audience `https://swdata.ai/mcp`;
- `.AddMcp()` Protected Resource Metadata;
- **a required, manually granted realm role `mcp-client`.** swdata.ai users sign up in the same realm, so without the role any site account could mint MCP tokens.
- Dynamic Client Registration off.

### 6. Exposure: Cloudflare Access plus an internal path

**Public route.** A Cloudflare Tunnel ingress rule (`swdata.ai`, path `^/mcp`) sends the public route to `mcpserver`. A Cloudflare Access application on that path has a **Service Auth** policy only.

- A request without a valid `CF-Access-Client-Id` / `CF-Access-Client-Secret` pair is rejected at Cloudflare and never reaches the host.
- McpServer also validates `Cf-Access-Jwt-Assertion` against the team's JWKS and the application's audience tag.
- A public caller therefore needs two independent credentials.
- If routing a path on a shared hostname proves troublesome, the fallback hostname is `mcp.swdata.ai`.

**Internal path.** On-host agents join a user-defined Docker network, `swdata-mcp`, that `mcpserver` is attached to, and call `http://mcpserver:<MCPSERVER_PORT>/mcp`.

- The Access-JWT check is skipped only for requests that arrive from that network's configured subnet.
- The API key is always required.

### 7. Limits, cost and audit

**Per-client limits** use ASP.NET Core `AddRateLimiter`, partitioned by `client_id`. A client record can override the defaults.

| Limit | Default |
| --- | --- |
| All calls | 60/min and 2,000/day |
| `semantic_search`, per client | 200/day |
| Embeddings, all clients combined | 2,000/day |

When a cap is hit, `semantic_search` is disabled for that client (or for everyone, for the global cap) until 00:00 UTC. The tools that cost nothing keep working.

**The limiter is in-memory.** That is acceptable for one instance; see *Revisit when*.

**Turn-level guardrails.** Per-client limits are the stateless replacement for the turn-level budget, repeat cache and per-turn `semantic_search` cap. No LLM topic classifier runs on MCP calls: the server never generates text, and an off-topic query returns only corpus data or nothing.

**Audit.** Each call writes a metadata-only row to `admin.mcp_audit`, which has a 90-day TTL. It is written fire-and-forget, following the `MongoCopilotTraceSink` pattern.

- **Recorded:** time, `clientId`, method, tool, argument *names* and value lengths, result count, outcome, duration, protocol version, and the client's name and version.
- **Never recorded:** argument values (queries, names) and result content.

**Telemetry.** A new meter, `StarWarsData.Mcp`, emits `starwars.mcp.calls`, `starwars.mcp.denied`, `starwars.mcp.ratelimited` and `starwars.mcp.embeddings`.

## Alternatives considered

- **A2A: delegate whole questions to the Ask agent.** Rejected for now. Each question runs swdata's LLM as well as the caller's, needs the full turn-level guardrail stack, and fits OpenClaw's asynchronous A2A outbound poorly. Revisit if external callers want swdata's composed answers or renders.
- **A bespoke REST API.** Rejected. It would need a client written for every agent framework; MCP is what OpenClaw and other agent hosts already speak.
- **`MapMcp` inside ApiService.** Rejected. The public route would reach a process that hosts unauthenticated admin, chat-history and BYOK endpoints, and that still trusts identity headers.
- **MCP OAuth with Keycloak from day one.** Deferred, not rejected. It is spec-conformant but heavy for one headless client. The policy-scheme design keeps it a drop-in addition (§5).
- **mTLS.** Rejected. Cloudflare Tunnel terminates TLS, so client-certificate auth would need Access mTLS rules plus certificate lifecycle management, with no gain over a service token plus an API key.
- **Network isolation only (no key on the internal path).** Rejected. [ADR-001](001-internal-api-auth.md) relied on network isolation, and the published port 9080 broke it ([ADR-017](017-internal-api-service-token.md)). The key is cheap, and it also provides per-client limits, audit and revocation.
- **Exposing the MongoDB MCP sidecar.** Rejected. It is generic database access, and ADR-014 already turned it off for swdata's own agents.

## Consequences

**Good:**

- External agents get swdata's KG and search through one standard endpoint. The tool code is reused, not duplicated, so a tool fix reaches the agents and MCP together.
- Spend is bounded by construction. No credential means no work. The tools that cost nothing need no cap beyond rate limits, and the embedding tool is capped per client and globally.
- The public surface is a process with no write paths, no admin endpoints and no user data.

**Bad:**

- **A sixth runtime component.** It needs an AppHost resource, a compose service, a container image, a LikeC4 element and a deploy step.
- **The tool contract becomes external.** A change to a tool's name, parameters or description now affects third parties. The `contracts/` snapshot test turns any such change into a deliberate edit.
- **API keys deviate from the MCP authorization spec.** Clients expecting OAuth discovery (`/.well-known/oauth-protected-resource`) won't find it until the OAuth scheme lands.
- **In-memory limits reset on restart,** so a client's daily counters restart too. This is acceptable at one instance with the global embedding cap in place.
- **Admin key-issuance depends on Admin-app protection.** The Admin app has no in-app authentication today. Issuing keys there makes protecting the Admin app a prerequisite; see [specs/049](../../specs/049-mcp-server-external-agents/spec.md), open question Q1.

## Revisit when

- A client that isn't owned by the site owner needs onboarding, or OpenClaw is to use `auth: "oauth"`: add the Keycloak `JwtBearer` scheme (§5).
- McpServer runs as more than one replica: move rate-limit and cap counters to MongoDB or Redis.
- A caller needs swdata's composed answers, renders or playbooks rather than raw data: evaluate A2A or an `ask` tool, with its own budget and guardrails.
- The C# SDK changes `SessionMode` defaults or drops legacy `initialize`, or a new spec revision supersedes 2026-07-28.
- Daily embedding spend from MCP clients exceeds the global cap on more than three days in a month.
