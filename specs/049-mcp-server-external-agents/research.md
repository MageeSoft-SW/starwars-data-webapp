# Research: MCP server for external agents

**Date**: 2026-12-12 · **Spec**: [spec.md](spec.md)

**Method**:

- Read the code at commit `2635282c2a`.
- Read the MCP specification site, and the C# SDK source at tag v2.4.1 (via `gh`).
- Checked the SDK's XML docs in the local NuGet cache (`C:\Users\admin\.nuget\packages\modelcontextprotocol*\2.4.1`).

## 1. The MCP specification today

**The current revision is 2026-07-28.** The landing page at <https://modelcontextprotocol.io/specification> is built from `schema/2026-07-28/schema.ts`. "MCP 2.0" isn't a spec name; it is the C# SDK's major version.

### Changes in 2026-07-28 that matter here

Source: <https://modelcontextprotocol.io/specification/2026-07-28/changelog>.

- **No protocol sessions** (SEP-2567). There is no `Mcp-Session-Id`. A server that needs state hands out its own handles as tool arguments.
- **No handshake** (SEP-2575). `initialize` and `notifications/initialized` are removed. Every request carries `_meta` with `io.modelcontextprotocol/protocolVersion` and `io.modelcontextprotocol/clientCapabilities`. `clientInfo` SHOULD be sent; a version mismatch returns -32022.
- **`server/discover` is mandatory.** It advertises the supported versions, capabilities and identity.
- **Server-to-client requests are gone.** Multi Round-Trip Requests replace them: an `InputRequiredResult` that the client answers by retrying. Every result carries `resultType`.
- **Removed:** `ping`, `logging/setLevel` and SSE resumability.
- **Deprecated:** sampling, roots, logging, the HTTP+SSE transport, and Dynamic Client Registration (Client ID Metadata Documents replace it).
- **Required headers:** `Mcp-Method` and `Mcp-Name`.

### Streamable HTTP

Source: <https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http>.

- **One message per request.** A POST carries one JSON-RPC message, and the reply is JSON or an SSE stream scoped to that request.
- **Headers.** `MCP-Protocol-Version` must match `_meta`; a mismatch gets 400 with -32020.
- **Origin.** The server MUST validate `Origin`.
- **Legacy methods.** GET and DELETE get 405.
- **Client fallback.** A client that gets an unrecognised 400 falls back to `initialize`.

### Authorization

Source: <https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization>.

- **Basis.** It is OAuth 2.1. Servers implementing it MUST serve Protected Resource Metadata (RFC 9728) and send `WWW-Authenticate: Bearer resource_metadata=…`.
- **Tokens.** Clients send the RFC 8707 `resource` parameter. Servers MUST validate the audience and MUST NOT pass tokens through.
- **Registration.** Client ID Metadata Documents are preferred, then pre-registration; DCR MAY be supported but is deprecated. PKCE is required.
- **Scope.** The section is framed as what HTTP implementations SHOULD follow. Our API-key scheme is a documented deviation ([ADR-016](../../eng/adr/016-public-mcp-server-for-external-agents.md) §5).

## 2. The C# SDK

The latest release is **2.4.1** (2026-12-04). 2.0.0 shipped on 2026-07-28, implementing that revision; see <https://devblogs.microsoft.com/dotnet/announcing-v20-of-the-official-mcp-csharp-sdk/>.

**Protocol support.** `McpServerOptions.ProtocolVersion` supports 2024-11-05 through 2026-07-28.

- With `null`, the default, the server negotiates per request.
- 2026-07-28 clients are served statelessly.
- Legacy `initialize` clients get their requested version, or 2025-11-25.
- `server/discover` is implemented: `RequestMethods.ServerDiscover`, with `ttlMs` and `cacheScope` filled in by default.

**Sessions.** `HttpServerTransportOptions.SessionMode` defaults to `HttpServerSessionMode.Stateless`. `Stateless = true` is a bool wrapper over it.

- In stateless mode, GET, DELETE and `/sse` are disabled, and no session ids are issued.
- `Stateful` refuses 2026-07-28 requests.
- `StatefulForInitializeClients` is a hybrid mode we don't need.

**API names checked in `ModelContextProtocol.Core.xml` / `ModelContextProtocol.xml` 2.4.1:**

- `McpServerTool.Create(AIFunction, McpServerToolCreateOptions)`.
- `McpServerToolCreateOptions`: `Name`, `Title`, `Description`, `ReadOnly`, `Idempotent`, `Destructive`, `OpenWorld`, `UseStructuredContent`, `OutputSchema`, `SerializerOptions`, `SchemaCreateOptions`, `Services`, `Meta`, `Icons`.
- `McpServerOptions`: `ServerInfo`, `ServerInstructions`, `ProtocolVersion`, `Capabilities`, `ToolCollection`, `Filters`, `ScopeRequests`.
- Builder: `WithTools(...)`, `WithRequestFilters(...)` (which exposes `ListToolsFilters` and `CallToolFilters`), `WithMessageFilters(...)`, and `WithHttpTransport(...)`.
- Authentication, from the `ProtectedMcpServer` sample at v2.4.1: `AddAuthentication(...).AddJwtBearer(...).AddMcp(o => o.ResourceMetadata = …)`, scheme `McpAuthenticationDefaults.AuthenticationScheme` (`"McpAuth"`), metadata at `/.well-known/oauth-protected-resource`. This is used only by the future OAuth scheme.

**Not verified:** `ModelContextProtocol.AspNetCore` isn't in the local cache yet, so its API names come from GitHub source at v2.4.1. Re-check them when the package is restored.

## 3. The existing tool surface

Paths are under `src/StarWarsData.Services/AI/`.

**Where the tools come from.** `AgentToolCatalog.BuildCopilotTools(graphRAG, kgAnalytics, wikiSearchProvider, serializerOptions, filterContext)` returns the 11 shared tools:

- `GraphRAGToolkit.AsAIFunctions`: 6 tools;
- `KGAnalyticsToolkit.AsAIFunctions`: 4 tools;
- `AddKeywordSearch`: 1 tool.

Each toolkit method becomes an `AIFunction` through `ToolArgumentCoercion.Create`, which wraps `AIFunctionFactory.Create` and binds a bare scalar or a comma-separated string to a list parameter.

**Shared state.** No data tool reads `AgentTurnState`, user identity, BYOK or `ICurrentRequestContext` directly. Continuity and realm come only through `IToolFilterContext` (`RequestContext/ToolFilterContext.cs`).

- In production that is `HttpToolFilterContext`. It reads `CurrentRequestContext`, which `AguiEnvelopeParserMiddleware` fills from tags in the AG-UI message, and only for the two AG-UI paths.
- MCP needs its own implementation (`McpClientToolFilterContext`).

**Constructors.** `GraphRAGToolkit` already accepts an optional `IToolFilterContext` (constructor at `Toolkits/GraphRAGToolkit.cs:51-62`), so it needs no code change. `KGAnalyticsToolkit` takes one in its constructor too.

**Cost.** Only `semantic_search` costs money. `SemanticSearchService.SearchAsync` embeds the query with `Settings.EmbeddingModel` (`text-embedding-3-small`, 1536 dimensions) on the server key, then runs `$vectorSearch` on `search.chunks`.

**Guardrails.** Whether each applies to a direct call:

| Guardrail | Level | Applies to a direct MCP call? |
| --- | --- | --- |
| `ResolveContinuity` clamp and notes, `MongoSafe.Sanitize`, limit and id clamps, coercion | inside the tool | **yes** |
| `UseAgentGuardrails` `InvokeToolAsync` (per-tool limits, repeat cache, evidence) | function middleware | no — it returns early when `AgentTurnState.Current` is null |
| `UseToolCallBudget` | function middleware | no — it counts against a throwaway turn |
| `UseStarWarsTopicGuardrail` | agent-run middleware | no — there is no user message |
| `UseOutputGuardrails` | chat client | no — there is no assistant text |

The existing tests that anchor the surface:

- `Unit/AgentToolCatalogTests.cs`: the 11 and 23 tool counts, the ≤ 900-character descriptions, the required parameters, the array schemas.
- `Unit/ToolkitContinuityTests.cs`.

## 4. Authentication and network today

**ApiService.**

- No authentication handler.
- `Program.cs` reads `X-User-Id` and `X-User-Roles` in the rate-limit middleware. A role of `admin`, or a BYOK user, skips `AskRateLimiter`.
- `SearchController.cs` duplicates that logic.
- Controllers bind `X-User-Id` with `[FromHeader]`.

**The Frontend.** `UserIdDelegatingHandler` (`Frontend/Services/AuthTokenDelegatingHandler.cs`) sets both headers from the Keycloak claims (realm `starwars-data`, client `starwars-frontend`, authority `https://auth.magaoidh.pro`).

**Compose** (`AppHost/Program.cs`, `ConfigureComposeFile`):

- `apiservice` is published on `${APISERVICE_HOST_PORT:-9080}`;
- `frontend` on 9081;
- `admin` on 9082;
- the dashboard on 18888, anonymous.

**The Admin app** has no in-app authentication, and its Hangfire dashboard uses `AllowAllAuthorizationFilter`. It references ApiService for service discovery only.

**Keycloak** is external; it is not an AppHost resource. Today the only client_credentials use is `starwars-api-admin` (`KeycloakAdminService`, for GDPR deletion).

**Audit precedent.** `CopilotTraceMiddleware` and `MongoCopilotTraceSink` write metadata-only rows fire-and-forget to `chat.copilot_traces`, with a TTL set by migration `0021`.

## 5. The consumer: OpenClaw 2026.12.10

These facts come from the bundled docs, checked from the unraid project thread.

- **Transports.** `mcp.servers.<name>` supports `transport: "streamable-http"` with a `url`. It sends `server/discover` first and falls back to `initialize`.
- **Auth options:**
  - `auth: "oauth"`: MCP OAuth with DCR and `openclaw mcp login`;
  - static `headers`, with `${ENV}` substitution;
  - mTLS (`clientCert` / `clientKey`).
- **Tool filtering.** A `toolFilter` include/exclude per server, plus per-agent tool allow/deny.
- **Network.** The gateway is on Tower's default Docker bridge and on Tailscale.

## 6. Authentication options compared

| | Per-client API key | MCP OAuth via Keycloak | Cloudflare Access service token | mTLS |
| --- | --- | --- | --- | --- |
| Spec conformance | deviation (documented) | conformant | n/a (edge) | n/a |
| OpenClaw support | `headers` + `${ENV}` | `auth: "oauth"`, interactive login | `headers` | `clientCert` |
| Headless-friendly | yes | refresh-token upkeep | yes | yes |
| Per-client limits and audit | yes (claims) | yes (claims) | coarse | yes |
| Revocation | Admin page, ≤ 60 s | Keycloak session/client | Cloudflare dashboard | CRL / rotation |
| Work to build | handler, collection, Admin page | Keycloak audience mapper, role, CIMD/pre-registration, PRM | Cloudflare config only | CA and rotation |
| Free-usage risk | none (owner-issued) | **high unless role-gated**: site users share the realm | none | none |

**Chosen:** the API key at the origin, plus the Access service token at the edge for the public route. OAuth is designed as a later, additional scheme.

## 7. MCP or A2A

**MCP tools.** The caller's model reasons, so swdata pays nothing for chat. The surface is deterministic. The tools already exist.

**A2A.** It delegates the question to Ask, which runs two models per question. It brings Ask's renders, which an external agent can't display, and its whole guardrail stack. OpenClaw's A2A outbound is asynchronous and message-based.

**Decision:** MCP now. A2A is a revisit trigger in ADR-016.
