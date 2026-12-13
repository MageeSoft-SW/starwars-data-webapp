# Feature Specification: MCP server for external agents

**Feature Branch**: `t3/design-swdata-mcp-server`
**Created**: 2026-12-12
**Status**: In Progress — deployed to Tower 2026-12-13 (0.129.3-1). US4, US1, US2, US3 (limits, caps, audit) live; the OpenClaw `swdata` agent uses the tools over the internal `swdata-mcp` network (pjmagee/unraid c8cfb79), negotiating 2026-07-28. Open: Admin key page (T032/T033, Q1) and the public Cloudflare Access route
**Related**: [plan.md](plan.md) · [research.md](research.md) · [data-model.md](data-model.md) · [contracts/](contracts/) · [quickstart.md](quickstart.md) · [constitution-amendment.md](constitution-amendment.md) · [ADR-016](../../eng/adr/016-public-mcp-server-for-external-agents.md) · [ADR-017](../../eng/adr/017-internal-api-service-token.md) · [ADR-001](../../eng/adr/001-internal-api-auth.md) · [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) · [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md)
**Input**: The owner asked: "look at the existing agent and its integration and tool calls, and how we may expose those to an external agent based on what is the best fit. Likely an MCP server with tools that needs some kind of authentication (we want to use the latest MCP 2.0 spec), stateless. Come up with the proper design and how it would work, then we build that, then we plug it into the OpenClaw agent." Later: "I think having MCP public is fine, but I want it to be authenticated and secure — I am not happy with someone using our MCP endpoint with 'free usage'."

**Decisions already made by the owner (2026-12-12):**

- **Authentication:** per-client API keys now, Keycloak OAuth later.
- **Exposure:** public at `swdata.ai/mcp`, authenticated, with no free usage.
- **Hosting:** a separate McpServer service.
- **OpenClaw:** OpenClaw on Tower uses an internal Docker network, not the public route.

## Background

swdata's data reaches people only through its own chat agents. Ask and Copilot run behind the AG-UI streams `/kernel/stream` and `/copilot/stream`. The owner's OpenClaw agent, `swdata`, runs on the same Unraid host (Tower). Today it answers from a shell, a local repo checkout and the web. It should answer from swdata's knowledge graph and search instead, and nothing else.

Exploring the code found that the 11 data tools both agents share are already self-contained `AIFunction`s. They are assembled by `AgentToolCatalog.BuildCopilotTools`, and none reads user identity or per-turn state. They can be published as MCP tools without a rewrite; see [research.md](research.md) §2.

Exploring also confirmed a standing hole. ApiService is published on the LAN at port 9080 and trusts the `X-User-Id` and `X-User-Roles` headers, so anyone on the LAN can claim to be an admin. That is fixed here ([ADR-017](../../eng/adr/017-internal-api-service-token.md)).

## User Scenarios & Testing *(mandatory)*

### User Story 1 — OpenClaw answers Star Wars questions from swdata's data (Priority: P1)

The owner asks the OpenClaw `swdata` agent something like "Who trained Count Dooku, and what happened to his master?" The agent calls swdata's MCP tools over Tower's internal network:

1. `search_entities` to resolve the names;
2. `get_relationships` for the training chain;
3. `semantic_search` for the narrative.

It answers from those results, citing the wiki links the tools return. It never falls back to web search.

**Why this priority**: it is the reason for the feature.

**Independent Test**: connect any MCP client (the C# SDK `McpClient`, or the MCP Inspector) to a local McpServer with a dev key. List the tools and call `search_entities` for "Count Dooku": the results carry `pageId` and `wikiUrl`.

**Acceptance Scenarios**:

1. **Given** a valid key with scope `swdata:kg.read`, **When** the client sends `server/discover` and then `tools/list`, **Then** it sees the 10 tools that cost nothing, each with its input schema, and no `semantic_search`.
2. **Given** a key with both scopes, **When** the client calls `semantic_search` with `{"query":"why did Anakin turn to the dark side"}`, **Then** it receives up to 5 chunks with `title`, `heading`, `continuity`, `wikiUrl` and `text`.
3. **Given** a client that speaks only the legacy `initialize` handshake, **When** it initializes and calls `tools/list`, **Then** it works too, and no `Mcp-Session-Id` header is returned.
4. **Given** a call with `{"continuity":"Legends"}`, **Then** results are Legends only. **Given** no `continuity` and a client with no default continuity, **Then** both continuities are returned, each item labelled.

---

### User Story 2 — Nobody gets free usage (Priority: P1)

Anyone on the internet can find `swdata.ai/mcp`. Without credentials the site owner issued, they can't get any data out of it or cost the owner anything.

**Why this priority**: an explicit condition the owner set for going public.

**Independent Test**: send `tools/list` and `tools/call` with no credentials, with only one of the two public credentials, and with a revoked key. Each is refused. No MongoDB query and no OpenAI call happens; spy services prove it in the Unit tier.

**Acceptance Scenarios**:

1. **Given** no Cloudflare Access service token, **When** a request hits `https://swdata.ai/mcp`, **Then** Cloudflare rejects it and it never reaches Tower.
2. **Given** a valid service token but no API key, or an invalid, expired or revoked one, **When** the request reaches McpServer, **Then** the response is 401 with `WWW-Authenticate: Bearer`, an empty body, and no indication of why.
3. **Given** a request that reaches McpServer from outside the internal network without a valid `Cf-Access-Jwt-Assertion`, **Then** the response is 401, even when the API key is valid.
4. **Given** 20 failed authentication attempts from one IP within a minute, **Then** further attempts from that IP get 429 for 10 minutes.
5. **Given** a key revoked in the Admin page, **When** its holder calls within 60 s, **Then** the call may still succeed. **After 60 s**, it is refused.

---

### User Story 3 — The owner controls clients, limits and spend (Priority: P2)

The owner opens Admin `/mcp-clients` and creates a client called "openclaw-swdata" with both scopes. They copy the key, which is shown once, into 1Password. Later they can:

- see when it was last used;
- change its limits;
- rotate the key;
- revoke it.

**Why this priority**: without issuance there are no clients; without limits there is no cost control.

**Independent Test**: create a client in the Admin page. The stored row holds no plaintext key, the key works against McpServer, and revoking it stops it working.

**Acceptance Scenarios**:

1. **Given** a client with 60 calls per minute, **When** it makes its 61st call within a minute, **Then** the call gets a JSON-RPC error carrying `retryAfterSeconds`, and HTTP 429 when the error arises before the tool runs.
2. **Given** a client that used its 200 `semantic_search` calls today, **When** it calls `semantic_search` again, **Then** the result is an error result saying semantic search is paused until 00:00 UTC. Every other tool keeps working.
3. **Given** the global cap of 2,000 embeddings a day is reached, **Then** `semantic_search` is paused for every client and the Admin page shows a warning.
4. **Given** any tool call, **Then** an `admin.mcp_audit` row records the client, tool, argument names, value lengths, result count, outcome and duration. It holds no argument values and no result content.

---

### User Story 4 — The internal API stops trusting anyone on the LAN (Priority: P1)

**Why this priority**: an existing hole that makes the system's own limits meaningless. It ships with, or before, the MCP server.

**Independent Test**: in a Unit-tier host, `POST /kernel/stream` with `X-User-Roles: admin` and no `X-Internal-Token` gets 401. The same request through the Frontend's HttpClient succeeds.

**Acceptance Scenarios**:

1. **Given** the published compose file, **Then** `apiservice` has no `ports:` entry.
2. **Given** a request without a valid `X-Internal-Token`, **Then** ApiService answers 401 and runs no controller, AG-UI stream or rate-limit logic.
3. **Given** a Production environment with no internal token configured, **Then** ApiService fails at startup.

---

### Edge Cases

- **A key valid for `swdata:kg.read` only calls `semantic_search` by name** (it's hidden from that client's `tools/list`): the call is refused with a JSON-RPC error `insufficient_scope` before the tool runs.
- **`keyword_search`'s description names `semantic_search`,** which a kg-only client cannot see. This is acceptable: a call is refused with a clear `insufficient_scope` message. The description is shared with the agents (ADR-013), so it isn't forked for MCP.
- **A tool result larger than 256 KB** (for example `get_relationships` in `network` mode at `limit=100`): replaced by an error result `result_too_large` asking the caller to narrow the query.
- **A request carrying an `Origin` header** (a browser): refused with 403 unless the origin is allowlisted. The allowlist is empty by default.
- **The OpenAI embeddings call fails:** `semantic_search` returns an error result, and the call doesn't count against the client's daily semantic cap.
- **MongoDB is unavailable:** tool calls return error results; authentication fails closed (401) when the client lookup can't reach the database and the cache has expired.
- **Clock skew around 00:00 UTC:** caps reset on the server's UTC date.
- **Restarts:** the per-minute and per-day counters are in memory and reset. The global embedding cap is rebuilt at startup from today's `admin.mcp_audit` rows (`semantic_search` with outcome `ok`), so a restart doesn't reopen spend.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: A new service, `StarWarsData.McpServer`, MUST serve MCP protocol revision 2026-07-28 over stateless Streamable HTTP at `POST /mcp`, and MUST also answer legacy `initialize` clients.
- **FR-002**: The service MUST expose exactly the 11 tools in [contracts/mcp-tools.md](contracts/mcp-tools.md), built by `AgentToolCatalog.BuildMcpTools`. Names, descriptions and parameters are shared with the agents' tools.
- **FR-003**: Every tool MUST be annotated read-only, idempotent, non-destructive and closed-world.
- **FR-004**: Every request to `/mcp` MUST authenticate with a per-client API key before any data access or OpenAI call.
- **FR-005**: Requests that are not on the internal network MUST also carry a valid Cloudflare Access assertion.
- **FR-006**: `tools/list` MUST list only the tools the client's scopes allow. A `tools/call` outside the client's scopes MUST be refused with `insufficient_scope`.
- **FR-007**: Per-client rate limits, a per-client daily `semantic_search` cap and a global daily embedding cap MUST be enforced. The defaults are in [data-model.md](data-model.md).
- **FR-008**: Each call MUST write a metadata-only audit row with no argument values and no result content.
- **FR-009**: The Admin app MUST provide `/mcp-clients`: create (key shown once), list with last-used time, edit scopes, limits and default continuity, rotate, and revoke.
- **FR-010**: Keys MUST be stored only as `HMAC-SHA256(pepper, secret)`.
- **FR-011**: Keys MUST expire. The default is 90 days.
- **FR-012**: ApiService MUST require `X-Internal-Token` on every request except the health endpoints, and MUST NOT publish a host port ([ADR-017](../../eng/adr/017-internal-api-service-token.md)).
- **FR-013**: The Frontend MUST send `X-Internal-Token` on every request to ApiService.
- **FR-014**: McpServer MUST NOT expose `render_*`, `load_skill`, `search_pages`, `get_page`, `follow_path`, or any MongoDB MCP tool.
- **FR-015**: McpServer MUST reject requests whose `Origin` header is not allowlisted, and requests with bodies over 64 KB. Each call MUST run under a 15 s timeout.

### Key Entities

- **MCP client** (`admin.mcp_clients`): a named machine caller. It carries key id, key hash, scopes, limits, default continuity, expiry, revocation and last use.
- **MCP audit record** (`admin.mcp_audit`): one row per MCP request, metadata only, expired after 90 days.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: OpenClaw's `swdata` agent answers the 10-question smoke set in [quickstart.md](quickstart.md) using only swdata MCP tools, with zero web-search or shell calls.
- **SC-002**: 100 % of unauthenticated, wrongly authenticated or out-of-scope requests in the Unit-tier contract suite are refused, with zero MongoDB or OpenAI calls observed.
- **SC-003**: Every tool's MCP input schema equals the agent `AIFunction`'s JSON schema. A Unit drift test enforces this.
- **SC-004**: An `admin.mcp_audit` scan finds zero argument values. The Unit test asserts that a canary query string never appears in a stored row.
- **SC-005**: p95 latency for the tools that cost nothing is under 1.5 s on Tower, measured from the OpenTelemetry `starwars.mcp.calls` histogram over the first week.
- **SC-006**: A spoofed `X-User-Roles: admin` request to ApiService without the internal token is refused, by a Unit test and by a manual check on Tower after deploy.

## Assumptions

- OpenClaw 2026.12.10 accepts a plain `http://` Streamable-HTTP URL with static `headers` on the internal network. Verify this in the OpenClaw phase.
- Cloudflare Access is available on the owner's Cloudflare account, and Service Auth policies can target a path on `swdata.ai`. If path-scoped Access on the shared hostname is a problem, use `mcp.swdata.ai`.
- One McpServer replica. In-memory limiter state is acceptable, with the global cap rebuilt from audit rows at startup.
- No new tool descriptions, so no golden-set eval is required (ADR-015). Changing any description during the build triggers the 3-replicate golden-set run.

## Out of scope

- A2A or an `ask` tool that runs swdata's own agents.
- MCP resources, prompts and subscriptions.
- The Keycloak OAuth scheme. It is designed in ADR-016 §5 and built when an outside client needs it.
- The OpenClaw configuration itself (`apps/OpenClaw/openclaw.json` in the unraid repo), the Cloudflare tunnel and Access setup, and removing OpenClaw's shell, GitHub PAT scripts and local checkout. All of these belong to the later deploy and wire-up phases. The sketch is in [quickstart.md](quickstart.md).

## Open questions

- **Q1 — Admin app protection.** The Admin app has no in-app authentication. It is published on the LAN at port 9082 and through `admin.swdata.ai`, with an allow-all Hangfire dashboard filter. The repo doesn't record whether `admin.swdata.ai` sits behind Cloudflare Access. Putting MCP key issuance there makes this a prerequisite. Options:
  - (a) confirm Cloudflare Access on `admin.swdata.ai`, and drop or bind-to-localhost the 9082 LAN port, in the same change;
  - (b) add Keycloak OIDC with an `admin` role to the Admin app;
  - (c) issue keys from an Aspire HTTP command or a CLI instead of a page.
  - **Recommendation: (a) now, (b) later.**
- **Q2 — The OpenClaw tool prefix.** How OpenClaw names MCP tools (`swdata__search_entities` or similar) decides the exact per-agent allowlist. Verify in the OpenClaw phase.
- **Q3 — The 2,000-a-day global embedding cap.** It assumes `text-embedding-3-small`-class pricing, which is well under $0.10 a day. The owner may want it lower or higher.
