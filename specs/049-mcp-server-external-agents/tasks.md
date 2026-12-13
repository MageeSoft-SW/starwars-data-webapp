---
description: "Task list for spec 049 — MCP server for external agents"
---

# Tasks: MCP server for external agents

**Input**: Design documents from `specs/049-mcp-server-external-agents/`

**Prerequisites**:

- [plan.md](plan.md)
- [spec.md](spec.md)
- [research.md](research.md)
- [data-model.md](data-model.md)
- [contracts/](contracts/)
- [quickstart.md](quickstart.md)

**Tests**: These are requested. Spec SC-002, SC-003, SC-004 and SC-006 and plan §Constitution Check (Principle III) require them.

- **Unit** tests use in-process `TestServer` hosts, with no Docker and no OpenAI.
- **Integration** tests use the Mongo Testcontainer.

**Organization**: by user story, in the order of [plan.md](plan.md) §Build phases.

- **US4** (API hardening) ships first and on its own.
- **US1** delivers the MCP endpoint.
- **US2** delivers the "no free usage" controls.
- **US3** delivers limits, caps, audit and key issuance.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: can run in parallel (different files, no dependencies).
- **[Story]**: US1–US4 from spec.md.

---

## Phase 1: Setup (Shared Infrastructure)

- [x] T001 Bump `ModelContextProtocol` 2.4.0 → 2.4.1 in `src/StarWarsData.ApiService/StarWarsData.ApiService.csproj`, `src/StarWarsData.Services/StarWarsData.Services.csproj` and `src/StarWarsData.Tests/StarWarsData.Tests.csproj`.
- [x] T002 Create `src/StarWarsData.McpServer/StarWarsData.McpServer.csproj` (Microsoft.NET.Sdk.Web; references Services, Models and ServiceDefaults; `ModelContextProtocol.AspNetCore` 2.4.1). Add it to `src/StarWarsData.slnx`, and add a `ProjectReference` from `src/StarWarsData.Tests/StarWarsData.Tests.csproj`.
- [x] T003 Run `dotnet restore src/StarWarsData.slnx --force`. Confirm zero NU1902/NU1903 warnings, and that `ModelContextProtocol.AspNetCore` 2.4.1 exposes the API names in research.md §2. Update research.md if any name differs.

---

## Phase 2: Foundational (Blocking Prerequisites)

- [x] T004 Add the settings to `src/StarWarsData.Models/Settings.cs` (`SettingsOptions`):
  - `InternalApiToken`;
  - `McpKeyPepper`;
  - `McpDefaultCallsPerMinute` (60), `McpDefaultCallsPerDay` (2000), `McpDefaultSemanticPerDay` (200), `McpGlobalEmbeddingsPerDay` (2000);
  - `McpKeyLifetimeDays` (90), `McpAuditRetentionDays` (90);
  - `McpAllowedOrigins` (empty), `McpInternalNetworks` (empty);
  - `McpCloudflareAccessTeamDomain`, `McpCloudflareAccessAud`.

  Also add `Collections.McpClients = "admin.mcp_clients"` and `Collections.McpAudit = "admin.mcp_audit"`.
- [x] T005 [P] Add migration `src/StarWarsData.MongoDbMigrations/migrations/0026-create-mcp-clients-and-audit.js`. It creates both collections and the indexes in data-model.md, idempotently: TTL on `admin.mcp_audit.expiresAt`, unique `keyId`, plus the query indexes.
- [x] T006 [P] Add `AgentToolCatalog.BuildMcpTools(graphRAG, kgAnalytics, wikiSearchProvider, serializerOptions, filterContext)` in `src/StarWarsData.Services/AI/AgentToolCatalog.cs`. It returns exactly the `BuildCopilotTools` set. Extend `src/StarWarsData.Tests/Unit/AgentToolCatalogTests.cs`: the MCP set equals the Copilot set by name and schema, and contains no excluded tools.
- [x] T007 [P] Add the meter `StarWarsData.Mcp` in `src/StarWarsData.ServiceDefaults/Extensions.cs` (`AddMeter`).

**Checkpoint**: the solution builds and the Unit tier passes.

---

## Phase 3: User Story 4 — The internal API stops trusting anyone on the LAN (Priority: P1) 🎯 ships first

**Goal**: ApiService accepts only requests carrying `X-Internal-Token`, and publishes no host port (ADR-017).

**Independent Test**: a spoofed `X-User-Roles: admin` request without the token gets 401; the Frontend's HttpClient path still works.

### Tests for User Story 4

- [x] T008 [P] [US4] Unit tests in `src/StarWarsData.Tests/Unit/ApiServiceInternalTokenTests.cs`, using a `TestServer` host like `AguiWireContractTests`:
  - no token → 401;
  - wrong token → 401;
  - a valid token passes;
  - an empty token in Production fails startup validation;
  - an empty token in Development passes through;
  - `IInternalCaller` parses user id, roles and admin only after acceptance;
  - `UserIdDelegatingHandler` adds `X-Internal-Token`.

### Implementation for User Story 4

- [x] T009 [US4] Add `IInternalCaller` / `InternalCaller` (UserId, Roles, IsAdmin, IsAuthenticated) and `InternalCallerMiddleware` (fixed-time compare, 401 with an empty body, health paths exempt, empty token allowed only in Development) under `src/StarWarsData.ApiService/Features/InternalAuth/`.
- [x] T010 [US4] Wire the middleware first after `MapDefaultEndpoints` in `src/StarWarsData.ApiService/Program.cs`. Replace the inline `X-User-Id` / `X-User-Roles` parsing in the rate-limit middleware with `IInternalCaller`. Validate the token at startup outside Development.
- [x] T011 [P] [US4] Use `IInternalCaller` in `src/StarWarsData.ApiService/Features/Search/SearchController.cs`, replacing the duplicated header parsing.
- [x] T012 [P] [US4] Send `X-Internal-Token` from `src/StarWarsData.Frontend/Services/AuthTokenDelegatingHandler.cs` (`UserIdDelegatingHandler`), reading `Settings:InternalApiToken`.
- [x] T013 [US4] Changes in `src/StarWarsData.AppHost/Program.cs` (done as host env `INTERNAL_API_TOKEN` via `ComposeSecrets`, not an AppHost parameter — see ADR-017 §2):
  - add the secret parameter `internal-api-token` and pass it to apiservice and frontend as `Settings__InternalApiToken`;
  - in `ConfigureComposeFile`, remove the `apiservice` `Ports`, the `webui` label and the `APISERVICE_HOST_PORT` env entry.
- [x] T014 [P] [US4] Update `specs/047-embedding-footprint-research/rollout.md`: replace the `:9080` usage with `docker exec` or a port-forward that sends the token.

**Checkpoint**: US4 complete; it can be merged and deployed alone.

---

## Phase 4: User Story 1 — OpenClaw answers from swdata's data (Priority: P1)

**Goal**: a stateless MCP endpoint at `POST /mcp` serving the 11 tools.

**Independent Test**: the SDK `McpClient` lists the tools and calls `search_entities` (quickstart §3).

### Tests for User Story 1

- [x] T015 [P] [US1] `src/StarWarsData.Tests/Unit/McpProtocolTests.cs`:
  - `server/discover` returns `serverInfo.name == "swdata"` and the tools capability;
  - a legacy `initialize` followed by `tools/list` works;
  - no `Mcp-Session-Id` header;
  - GET `/mcp` → 405.

  This uses a test auth scheme that admits a fixed client.
- [x] T016 [P] [US1] `src/StarWarsData.Tests/Unit/McpToolContractTests.cs`:
  - `tools/list` (all scopes) equals `BuildMcpTools` by name, description and input schema;
  - every tool has `readOnlyHint`, `idempotentHint` and `!destructiveHint` and `!openWorldHint`;
  - the result equals the committed snapshot `specs/049-mcp-server-external-agents/contracts/mcp-tools.snapshot.json`, with an env var to regenerate it.

### Implementation for User Story 1

- [x] T017 [US1] `src/StarWarsData.McpServer/McpClientToolFilterContext.cs`: an `IToolFilterContext` whose `Continuity` comes from the current user's `default_continuity` claim via `IHttpContextAccessor`; `Realm` is null.
- [x] T018 [US1] `src/StarWarsData.McpServer/McpToolRegistration.cs`:
  - builds the singleton toolkits the way `CopilotAgent.Build` does (GraphRAGToolkit, KGAnalyticsToolkit with `includeTimelineCategories: false`, StarWarsWikiSearchProvider), using `McpClientToolFilterContext`;
  - converts them with `McpServerTool.Create(fn, ReadOnly/Idempotent/!Destructive/!OpenWorld/UseStructuredContent)`;
  - `McpInstructions.Text` per contracts/mcp-tools.md.
- [x] T019 [US1] `src/StarWarsData.McpServer/Program.cs`:
  - ServiceDefaults; Mongo client; `KnowledgeGraphQueryService`, `SemanticSearchService` and the embedding generator, registered the way `Services/HostingExtensions.cs` does it;
  - `AddMcpServer` with ServerInfo and instructions;
  - `WithHttpTransport(Stateless)`;
  - `MapMcp("/mcp").RequireAuthorization("mcp")`.
- [x] T020 [US1] Register the `mcpserver` resource in `src/StarWarsData.AppHost/Program.cs` and `src/StarWarsData.AppHost/StarWarsData.AppHost.csproj`:
  - references: mongo, the OpenAI key and the DB name;
  - registry tag;
  - compose: no `ports`, `networks: [default, swdata-mcp]` with `swdata-mcp` declared external, and an Unraid icon label.

**Checkpoint**: an MCP client with a test key can list and call tools locally.

---

## Phase 5: User Story 2 — Nobody gets free usage (Priority: P1)

**Goal**: every request needs an owner-issued key, and the public path also needs Cloudflare Access. Refusals do no data work.

**Independent Test**: no key, a bad key, a revoked key or a missing Access JWT on the public path is refused, with zero Mongo or OpenAI calls.

### Tests for User Story 2

- [x] T021 [P] [US2] `src/StarWarsData.Tests/Unit/McpAuthTests.cs`, with an in-memory `IMcpClientStore` fake and spy embedding and Mongo dependencies:
  - no key → 401 with `WWW-Authenticate: Bearer`;
  - a malformed, wrong-secret, expired or revoked key → 401 with an empty body;
  - a valid key → 200;
  - a public-path request without a valid Access JWT → 401;
  - a foreign `Origin` → 403;
  - a body over 64 KB → 413;
  - 21 failures from one IP → 429;
  - spies record zero calls on every refusal.
- [x] T022 [P] [US2] Scope tests in `McpAuthTests.cs`: a kg-only key's `tools/list` omits `semantic_search`, and calling it gets `insufficient_scope`.

### Implementation for User Story 2

- [x] T023 [P] [US2] `src/StarWarsData.McpServer/Auth/McpApiKey.cs`: key format parse and generate, and `Hash(pepper, secret)` (HMAC-SHA256, base64), with a fixed-time compare. Place it in `src/StarWarsData.Services/Mcp/` instead if the Admin app needs it (it does, T032), and reference it from both.
- [x] T024 [P] [US2] `src/StarWarsData.Services/Mcp/McpClientRecord.cs` and `McpClientStore.cs`: the `admin.mcp_clients` model, lookup by `keyId` with a 60 s `IMemoryCache`, and `lastUsedAt` written at most once a minute.
- [x] T025 [US2] `src/StarWarsData.McpServer/Auth/McpApiKeyAuthenticationHandler.cs`: scheme `McpApiKey`, claims `client_id`, `scope`, `default_continuity` and `mcp_path`, 401 with `WWW-Authenticate: Bearer`.
- [x] T026 [US2] `src/StarWarsData.McpServer/Auth/McpRequestGuards.cs`:
  - forwarded-headers trust;
  - internal/public path classification from `McpInternalNetworks`;
  - the pre-auth failure limiter per IP;
  - the Origin allowlist;
  - the 64 KB body limit;
  - the Cloudflare Access JWT check on the public path (JWKS from `https://<team>/cdn-cgi/access/certs`, audience `McpCloudflareAccessAud`).
- [x] T027 [US2] `src/StarWarsData.McpServer/Filters/ScopeToolFilters.cs`: a `ListToolsFilters` entry that removes tools outside the scopes, and a `CallToolFilters` entry that refuses them. Tool to scope: `semantic_search` → `swdata:search.semantic`, everything else → `swdata:kg.read`.
- [x] T028 [US2] Wire authentication, the guards and the filters in `src/StarWarsData.McpServer/Program.cs`. (No HTTP request logging, and OTel does not record request headers, so the `Authorization` and `Cf-Access-*` headers never reach logs; see contracts/http.md.)

**Checkpoint**: the endpoint is safe to expose.

---

## Phase 6: User Story 3 — The owner controls clients, limits and spend (Priority: P2)

**Goal**: per-client limits, semantic caps, a metadata-only audit log, and key issuance in Admin.

**Independent Test**: create a client in Admin, use it, hit the limits, revoke it; the audit rows hold no values.

### Tests for User Story 3

- [x] T029 [P] [US3] `src/StarWarsData.Tests/Unit/McpLimitsTests.cs`:
  - the 61st call in a minute → 429 with `Retry-After`;
  - the 201st `semantic_search` → `semantic_search_paused` (client) while other tools still work;
  - the global cap → `scope: "global"`;
  - an embedding failure is not counted.
- [x] T030 [P] [US3] `src/StarWarsData.Tests/Unit/McpAuditPrivacyTests.cs`:
  - a canary query string appears in no field of the captured audit row;
  - the row has argument names, kinds and lengths, plus outcome and duration.

### Implementation for User Story 3

- [x] T031 [US3] `src/StarWarsData.McpServer/Filters/` holds the call-time controls:
  - `ClientRateLimits`: a token bucket per minute and a fixed window per day, partitioned by `client_id`, honouring record overrides;
  - `SemanticCapFilter`: per-client and global daily counters, with the global count rebuilt at startup from today's audit rows;
  - timeout and size: 15 s, and a result over 256 KB becomes an error result `result_too_large`;
  - `AuditFilter` plus `McpAuditSink`: fire-and-forget to `admin.mcp_audit`, shaped as in data-model.md;
  - `McpTelemetry` counters and histogram.
- [ ] T032 [US3] Admin `McpClientAdminService` in `src/StarWarsData.Admin/Features/McpClients/McpClientAdminService.cs`: create (returns the key once), list with last use and today's counts from the audit log, update scopes, limits and default continuity, rotate, revoke.
- [ ] T033 [US3] Admin page `src/StarWarsData.Admin/Components/Pages/McpClients.razor` (`/mcp-clients`, MudBlazor):
  - a table of clients;
  - a create dialog with a one-time key reveal and copy;
  - edit, rotate and revoke actions;
  - a global-cap warning;
  - a nav link.

  Pass `MCP_KEY_PEPPER` (ComposeSecrets.McpKeyPepper) to admin in the compose customisation. **Blocked on spec Q1** (Admin protection) for production use. Validate with Chrome DevTools MCP (Principle IV).

**Checkpoint**: all stories functional.

---

## Phase 7: Polish & Cross-Cutting Concerns

- [x] T034 [P] `src/StarWarsData.Tests/Integration/McpServerToolsIntegrationTests.cs`: the Mongo Testcontainer is seeded with a handful of `kg.nodes` and `kg.edges`; the SDK `McpClient` with `HttpClientTransport` calls each KG tool; the migration `0026` indexes exist.
- [x] T035 [P] `eng/docs/mcp-server.md` operator guide, built from quickstart.md: issue and rotate a key, run locally, connect OpenClaw, set up Cloudflare.
- [x] T036 [P] `eng/diagrams/model.c4` and `views.c4`: the `mcpServer` webapp in `unraid.swdata`, an `openclaw` external system, `cloudflare` → `mcpServer` "Proxies swdata.ai/mcp (Access service token)", and `mcpServer` → `mongodb` / `openai` edges. Validate with the LikeC4 CLI.
- [x] T037 Apply [constitution-amendment.md](constitution-amendment.md) to `.specify/memory/constitution.md`, add the CLAUDE.md Authoritative References rows, and set ADR-001 to `Superseded` and ADR-016 and ADR-017 to `Accepted` (adr-design-docs schema).
- [x] T038 Run `dotnet csharpier check src`, `dotnet build src/StarWarsData.slnx`, and the `Unit|Integration` tiers.
- [ ] T039 Optional, Agent tier: an MCP parity eval comparing a golden-set subset through `McpClient` tools with in-process tools (spec 046 harness).

---

## Dependencies & Execution Order

- **Setup (T001–T003)** → **Foundational (T004–T007)** → stories.
- **US4 (T008–T014)** depends only on T004. It is independent of the MCP server and ships first.
- **US1 (T015–T020)** depends on Foundational.
- **US2 (T021–T028)** depends on US1's host (T019).
- **US3 (T029–T033)** depends on US2's claims (T025). T033 is blocked on spec Q1 for production.
- **Polish** follows the stories it documents.

## Parallel Example

```text
After T004: T005, T006, T007, T008 in parallel.
US4: T011, T012, T014 in parallel after T009.
US2: T021, T022, T023, T024 in parallel.
```

## Implementation Strategy

1. **MVP-0 (security fix):** Setup, Foundational and US4. Deploy to Tower. This closes the port-9080 spoof.
2. **MVP-1:** US1 and US2. The endpoint is reachable on the internal network with keys; keys are issued by a temporary seed script or a direct Admin service call until T033.
3. **US3:** limits, caps, audit and the Admin page. Only then add the Cloudflare public route.
4. **Polish,** then the deploy and wire-up phase in the unraid repo.
