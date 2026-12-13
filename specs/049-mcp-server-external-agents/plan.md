# Implementation Plan: MCP server for external agents

**Branch**: `t3/design-swdata-mcp-server` (design); build branch to be cut after approval | **Date**: 2026-12-12 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/049-mcp-server-external-agents/spec.md`

## Summary

A new `StarWarsData.McpServer` service serves the 11 read-only data tools that swdata's agents already use, as a stateless MCP endpoint (protocol 2026-07-28, legacy `initialize` accepted).

- **Authentication:** owner-issued per-client API keys. The public route `swdata.ai/mcp` additionally sits behind a Cloudflare Access service-token policy. On-host agents (OpenClaw) use the internal Docker network `swdata-mcp`.
- **Controls:** per-client rate limits, `semantic_search` caps and a metadata-only audit log keep usage bounded and visible.
- **Same change:** ApiService stops publishing port 9080 and requires an internal service token, which closes the `X-User-Roles: admin` spoof.

Decisions: [ADR-016](../../eng/adr/016-public-mcp-server-for-external-agents.md), [ADR-017](../../eng/adr/017-internal-api-service-token.md).

## Technical Context

**Language/Version**: C# preview on .NET 11 (`net11.0`), nullable enabled (as the rest of `src/`).

**Primary Dependencies**:

- `ModelContextProtocol.AspNetCore` 2.4.1 (new);
- `ModelContextProtocol` 2.4.0 → 2.4.1 in ApiService, Services and Tests;
- `Microsoft.AspNetCore.Authentication.JwtBearer`, used for Cloudflare Access JWT validation and later Keycloak;
- `System.Threading.RateLimiting`, which is built in;
- the existing `StarWarsData.Services` toolkits, MongoDB.Driver, and the OpenAI embedding client.

**Storage**: MongoDB. New `admin.mcp_clients` and `admin.mcp_audit` collections, created by migration `0026` ([data-model.md](data-model.md)). Reads of `kg.*`, `search.chunks` and `galaxy.years` are unchanged. `keyword_search` reads `raw.pages`, as it already does for the Copilot.

**Testing**: MSTest on Microsoft.Testing.Platform, with the tiers from `TestTiers.cs`.

**Target Platform**: a Linux container on Tower (Unraid) via the generated compose file, plus local Aspire.

**Project Type**: a new web-service project in the existing Aspire solution.

**Performance Goals**: p95 under 1.5 s for the tools that cost nothing (SC-005); the expected load is one agent at a time.

**Constraints**:

- each call ≤ 15 s;
- request body ≤ 64 KB and results ≤ 256 KB;
- no chat-model usage;
- embedding spend capped at 2,000 a day globally.

**Scale/Scope**: one replica, one to a few clients.

## Constitution Check

*GATE: must pass before the build. Re-check after Phase 1.*

| Principle | Status | How |
| --- | --- | --- |
| I. Library-first, deviations documented | ✅ with ADR | Official MCP C# SDK, ASP.NET Core authentication and rate limiting. Two deviations are recorded in ADR-016 with *Revisit when*: API keys instead of MCP OAuth, and an in-memory limiter. |
| II. Production data safety | ✅ | The MCP server reads public corpus collections only; it writes only `admin.mcp_audit` and `admin.mcp_clients.lastUsedAt`. Dev runs use `starwars-dev`. Tests use a Testcontainer. |
| III. Test tiers | ✅ | Unit: contract, auth, scope, limits, audit privacy, ApiService token (no Docker, no OpenAI; spies for Mongo and embeddings). Integration: real Mongo plus the SDK client. Agent: optional parity eval. |
| IV. UI validated via Chrome DevTools MCP | ✅ planned | The Admin `/mcp-clients` page is validated before report-back. |
| V. Eng docs in sync | ✅ planned | ADR-016 and ADR-017; LikeC4 `model.c4` gets an `mcpServer` component, an OpenClaw actor and the Access route, in the build PR. `eng/docs/mcp-server.md` is the operator guide. CLAUDE.md gets reference rows. ADR-001 is marked Superseded on acceptance. |
| VI. KG-first runtime | ✅ | The exposed tools read `kg.*`, `search.chunks` and `galaxy.years`. The raw-pages fallbacks `search_pages` and `get_page` are not exposed. `keyword_search` (raw full text) is already a shared Copilot tool and is unchanged. |
| VII. Global filter respect | ⚠ amendment | There is no site filter on MCP. Continuity is the tool argument, or a per-client default under the ADR-013 clamp. The constitution amendment adds an MCP clause next to the ADR-009 exemption ([constitution-amendment.md](constitution-amendment.md)). |
| VIII. SP-4 on Explore pages | n/a | The Admin page is not an Explore page. |
| Architecture: "The API is internal-only" | ⚠ amendment | The API stays internal and gains a service token (ADR-017). The new public surface is a separate service (ADR-016). The Authentication bullet is rewritten in the amendment. |
| Architecture: AI stack (MEAI and Agent Framework, no Semantic Kernel) | ✅ | Tools stay MEAI `AIFunction`s; the MCP SDK wraps them. |
| Architecture: tools via `AgentToolCatalog` | ✅ | New `BuildMcpTools`, guarded by `AgentToolCatalogTests`. |
| ADR-012 (Settings for model, effort, tier) | ✅ | Only `Settings.EmbeddingModel` is used. No chat model is configured. |
| ADR-013 (tool surface and clamp) | ✅ | Descriptions are reused unchanged; the clamp applies to the client default. |
| ADR-014 (guardrails) | ✅ | Tool-level guards apply. Per-client limits replace the turn-level guards for MCP, recorded in ADR-016. The Mongo MCP read tools are not exposed. |
| ADR-015 / spec 046 evals | ✅ | No prompt or description changes, so no golden-set run is required. Any description change made during the build triggers the 3-replicate run. |
| `chat.copilot_traces` privacy | ✅ | `admin.mcp_audit` follows the same rule (no values, no user ids), enforced by a canary test. |

## Project Structure

### Documentation (this feature)

```text
specs/049-mcp-server-external-agents/
├── spec.md
├── plan.md                      # this file
├── research.md
├── data-model.md
├── quickstart.md
├── constitution-amendment.md    # proposed text; applied after owner approval
├── contracts/
│   ├── mcp-tools.md
│   ├── http.md
│   └── mcp-tools.snapshot.json  # generated in the build phase
└── tasks.md                     # /speckit-tasks, build phase
```

### Source Code

```text
src/
├── StarWarsData.McpServer/                     # NEW
│   ├── Program.cs                              # host, auth, limiter, AddMcpServer/MapMcp
│   ├── Auth/
│   │   ├── McpApiKeyAuthenticationHandler.cs   # scheme "McpApiKey"
│   │   ├── CloudflareAccessValidator.cs        # Cf-Access-Jwt-Assertion check, public path
│   │   ├── McpClientStore.cs                   # admin.mcp_clients reader, 60 s cache, lastUsedAt
│   │   └── McpPathClassifier.cs                # internal vs public
│   ├── Filters/
│   │   ├── ScopeToolFilters.cs                 # ListToolsFilters + CallToolFilters
│   │   ├── SemanticCapFilter.cs
│   │   ├── TimeoutAndSizeFilter.cs
│   │   └── AuditFilter.cs                      # admin.mcp_audit, fire-and-forget
│   ├── McpClientToolFilterContext.cs           # IToolFilterContext from default_continuity claim
│   └── McpTelemetry.cs                         # meter StarWarsData.Mcp
├── StarWarsData.Services/AI/AgentToolCatalog.cs     # + BuildMcpTools(...)
├── StarWarsData.Models/Settings.cs                  # + Mcp* settings, Collections.McpClients/McpAudit, InternalApiToken
├── StarWarsData.Admin/…/McpClients/                 # NEW page /mcp-clients + McpClientAdminService
├── StarWarsData.ApiService/
│   ├── Program.cs                                   # InternalCallerMiddleware first; IInternalCaller replaces inline parsing
│   └── Features/Search/SearchController.cs          # use IInternalCaller
├── StarWarsData.Frontend/Services/AuthTokenDelegatingHandler.cs  # + X-Internal-Token
├── StarWarsData.AppHost/Program.cs                  # mcpserver resource; host-env secrets INTERNAL_API_TOKEN, MCP_KEY_PEPPER (ComposeSecrets);
│                                                    # compose: drop apiservice port, mcpserver networks [default, swdata-mcp(external)]
├── StarWarsData.MongoDbMigrations/migrations/0026-create-mcp-clients-and-audit.js
├── StarWarsData.ServiceDefaults/Extensions.cs       # + AddMeter("StarWarsData.Mcp")
└── StarWarsData.Tests/
    ├── Unit/McpToolContractTests.cs                 # tools/list == snapshot == BuildMcpTools schemas
    ├── Unit/McpAuthTests.cs                         # 401/403/429, revoked/expired, Access JWT, Origin, size; no Mongo/OpenAI on deny
    ├── Unit/McpProtocolTests.cs                     # server/discover, legacy initialize, no Mcp-Session-Id
    ├── Unit/McpAuditPrivacyTests.cs                 # canary never stored
    ├── Unit/ApiServiceInternalTokenTests.cs         # spoofed X-User-Roles without token → 401
    └── Integration/McpServerToolsIntegrationTests.cs # McpClient + HttpClientTransport against seeded kg.*
eng/
├── adr/016-…, adr/017-…                             # this phase
├── docs/mcp-server.md                               # build phase: operator guide (issue key, rotate, connect)
└── diagrams/model.c4                                # build phase: mcpServer, openclaw actor, CF Access route
```

**Structure Decision**: a new project beside ApiService, Admin and Frontend in `StarWarsData.slnx`. It references `StarWarsData.Services`, `StarWarsData.Models` and `StarWarsData.ServiceDefaults`. Feature folders follow the constitution: `Auth/` and `Filters/` are feature-shaped, and there are no `Controllers/`.

## How a call flows

```text
OpenClaw (Tower) ──http://mcpserver:<MCPSERVER_PORT>/mcp──┐   (Docker network swdata-mcp; API key)
Off-host client ──https://swdata.ai/mcp──► Cloudflare Access (service token) ─► Tunnel ─┤
                                                                                       ▼
McpServer: forwarded-headers → path classify → pre-auth IP limiter → Origin/size
          → [public] Access JWT → API key auth → client rate limiter
          → MCP SDK (stateless) → ListTools/CallTool filters (scope, semantic cap, timeout, audit)
          → AIFunction from AgentToolCatalog.BuildMcpTools → KnowledgeGraphQueryService / SemanticSearchService → MongoDB (+ OpenAI embeddings)
```

**Wiring sketch** (build-phase reference, not final code):

```csharp
builder.Services
    .AddAuthentication(McpApiKeyDefaults.Scheme)
    .AddScheme<McpApiKeyOptions, McpApiKeyAuthenticationHandler>(McpApiKeyDefaults.Scheme, null);
builder.Services.AddAuthorization(o => o.AddPolicy("mcp", p => p.RequireAuthenticatedUser().RequireClaim("client_id")));
builder.Services.AddRateLimiter(/* partition by client_id; see data-model.md */);

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "swdata", Title = "swdata.ai Star Wars knowledge", Version = version };
        o.ServerInstructions = McpInstructions.Text;
    })
    .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools(sp => AgentToolCatalog.BuildMcpTools(/* singletons + McpClientToolFilterContext */)
        .OfType<AIFunction>()
        .Select(f => McpServerTool.Create(f, new() { ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false, UseStructuredContent = true })))
    .WithRequestFilters(f => { /* ListToolsFilters: scope; CallToolFilters: scope, semantic cap, timeout, audit */ });

app.UseForwardedHeaders(/* CF-Connecting-IP from tunnel network only */);
app.UseMiddleware<McpRequestGuards>();   // path classify, pre-auth limiter, Origin, size, Access JWT
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapMcp("/mcp").RequireAuthorization("mcp").RequireRateLimiting("mcp-client");
```

The `WithTools` overload that takes a service-provider factory must be confirmed against `ModelContextProtocol.AspNetCore` 2.4.1. If there isn't one, build the tool list once at startup from resolved singletons and pass `IEnumerable<McpServerTool>`.

## Build phases (for `/speckit-tasks`)

1. **ApiService hardening (ADR-017).** Token parameter, middleware, `IInternalCaller`, the Frontend header, the compose port removal, updating `rollout.md`, Unit tests. This can ship alone, first.
2. **Shared plumbing.** Settings, collections, migration `0026`, `BuildMcpTools` plus a catalog test, `McpClientToolFilterContext`, the meter.
3. **McpServer core.** The project, the AppHost resource, the SDK wiring, the tool contract snapshot and tests, and the protocol tests.
4. **Authentication and limits.** The key handler and store, scopes, the rate limiters, the semantic caps, the Access JWT check, path classification, and their tests.
5. **Audit.** The filter, the privacy test, the startup cap rebuild.
6. **Admin `/mcp-clients`.** The page and service, with Chrome DevTools validation. Resolve spec Q1 (Admin protection) first.
7. **Docs.** `eng/docs/mcp-server.md`, LikeC4, the CLAUDE.md rows, applying the constitution amendment, ADR-001 → Superseded.
8. **Integration tests,** and the optional Agent-tier MCP parity eval.
9. **Deploy and wire-up** (separate, in the unraid repo):
   - create the `swdata-mcp` network;
   - set up the Cloudflare tunnel rule and Access app;
   - put the secrets in 1Password and `.env`;
   - configure `apps/OpenClaw/openclaw.json` `mcp.servers.swdata` and `agents.entries.swdata`;
   - remove OpenClaw's shell, GitHub PAT scripts and checkout;
   - replace the heartbeat cron.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
| --- | --- | --- |
| A sixth runtime project (`StarWarsData.McpServer`) | The public route must not reach ApiService, which hosts admin, chat and BYOK endpoints and trusts identity headers | `MapMcp` in ApiService would put the public edge on the least-protected process (ADR-016) |
| Two credentials on the public path (Access token and API key) | The owner requires no free usage; the edge credential stops anonymous traffic before it reaches Tower | A key alone still lets the internet reach the origin and spend CPU on rejections; Access alone has no per-client limits or audit |
