# ADR-017: Internal API Service Token

**Status:** Accepted — 2026-12-13; implemented on branch `049-mcp-server-external-agents` (`ApiService/Features/InternalAuth`, compose `INTERNAL_API_TOKEN`). ADR-001 marked Superseded.
**Date:** 2026-12-12
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-016 Public MCP Server for External Agents](016-public-mcp-server-for-external-agents.md), [ADR-009 Public Read-Only Corpus-Stats Surface](009-public-readonly-corpus-stats-surface.md), [Design-017 Aspire Publish/Deploy Workflow](../../specs/017-aspire-publish-deploy-workflow/spec.md), [Design-049 MCP Server for External Agents](../../specs/049-mcp-server-external-agents/spec.md)
**Supersedes:** [ADR-001 Internal API Authentication via X-User-Id Header](001-internal-api-auth.md)

## Context

[ADR-001](001-internal-api-auth.md) made the Frontend forward identity to ApiService in plain headers. `UserIdDelegatingHandler` (`src/StarWarsData.Frontend/Services/AuthTokenDelegatingHandler.cs`) sets `X-User-Id` and `X-User-Roles`, and ApiService trusts them without checking. ADR-001 accepted this on one condition: "**Network isolation is the security boundary** … If the API were ever exposed publicly, this pattern would need to be replaced with proper token validation."

That condition no longer holds. The compose customisation in `src/StarWarsData.AppHost/Program.cs` publishes ApiService on the host:

```csharp
service.Ports = ["${APISERVICE_HOST_PORT:-9080}:${APISERVICE_PORT}"];
```

Anyone on the LAN can therefore call `http://<tower>:9080` directly. The consequences:

- **Bypass the AI rate limits by claiming to be an admin.** Send `X-User-Roles: admin`, which `Program.cs` checks to skip `AskRateLimiter`. Every turn then spends swdata's OpenAI budget.
- **Impersonate any user.** Send `X-User-Id: <sub>` to read or delete their chat sessions (`ChatSessionsController`) or their settings (`UserSettingsController`), or to borrow their stored BYOK key for agent turns (`ByokChatClient`).
- **Call any `/api/admin/*` endpoint on ApiService.** ADR-001 itself notes these "are not protected at the API level".

The same header parsing is duplicated in `Program.cs` (rate-limit middleware) and `Features/Search/SearchController.cs`.

ADR-001's reasons for rejecting JWT forwarding still hold: `GetTokenAsync` is unreliable over Blazor Server circuits. What fails is only the assumption that the network is the boundary. [ADR-016](016-public-mcp-server-for-external-agents.md) also adds a public machine surface. It is a separate service, but it raises the cost of leaving the internal API's trust model implicit.

### Options considered

- Stop publishing the port, and nothing else.
- Add a shared service token between the Frontend and ApiService.
- Mutual TLS between containers.
- Forward the user's JWT (ADR-001 Option A) or put a YARP BFF in front (Option C).

## Decision

**ApiService accepts a request only if it carries a valid internal service token. Identity headers are trusted only on such requests. The ApiService host port is no longer published.**

1. **No host port.** Remove `service.Ports` for `apiservice` and the `APISERVICE_HOST_PORT` env-file entry from the compose customisation. The Unraid `webui` label for `/swagger` goes too.
   - The Frontend reaches ApiService on the compose network, as before.
   - Operators who need direct access use `docker exec` or a temporary port-forward, sending the token.
   - Docs that use `:9080` are updated, starting with `specs/047-embedding-footprint-research/rollout.md`.
2. **Service token.**
   - The compose customisation gives ApiService and the Frontend `Settings__InternalApiToken: "${INTERNAL_API_TOKEN:?…}"`. This is the same host-env pattern as `KEYCLOAK_ADMIN_SECRET` (`ComposeSecrets.InternalApiToken` in `AppHost/Program.cs`).
   - The value never enters the published template or the AppHost parameters. It lives in 1Password and the deploy host's `.env`.
   - `:?` makes `docker compose up` refuse to start when the value is missing.
   - Local `aspire run` / `dotnet run` (Development) needs no token at all.
3. **Frontend.** `UserIdDelegatingHandler` adds `X-Internal-Token` to every request on the `StarWarsData` HttpClient.
4. **ApiService middleware.** `InternalCallerMiddleware` runs first after `MapDefaultEndpoints`.
   - It compares `X-Internal-Token` in fixed time (`CryptographicOperations.FixedTimeEquals`).
   - A missing or wrong token gets 401 with an empty body.
   - Health endpoints (`/health`, `/alive`) are exempt. ServiceDefaults maps them only in Development. `/api/stats/*` ([ADR-009](009-public-readonly-corpus-stats-surface.md)) is **not** exempt, because it is still reached only through the Frontend.
   - In Development, an empty configured token disables the check, which keeps `dotnet run` and the Unit tier working. Outside Development, an empty token **fails startup**.
5. **One accessor for identity.** `IInternalCaller` exposes `UserId`, `Roles`, `IsAdmin` and `IsAuthenticated`, read from the headers only after the middleware has accepted the token.
   - It replaces the inline parsing in `Program.cs` and `SearchController.cs`.
   - The `[FromHeader(Name = "X-User-Id")]` controller parameters, `ByokChatClient` and `ReasoningEffortChatClient` keep reading the trusted header. The Ask and Copilot trace recorder receives only the `IsAuthenticated` flag from the rate limiter.
   - For the [separate message audit](../docs/chat-submissions.md), the Frontend sends an anonymous browser proof (`X-Chat-Guest`) only on chat submissions and owner controls. `IInternalCaller` ignores this header for authenticated callers. The Blazor composer supplies `X-Chat-Submission` and `X-Chat-Prompt-Length` on each turn so the API can recognise retries and isolate user text from the AG-UI envelope. These headers are trusted only behind the same service token.
6. **The Admin app is not a client.** It references ApiService only for service discovery and makes no HTTP calls to it. If it ever does, it uses the same token.

## Alternatives considered

- **Removing the port only.** It closes today's hole, but the trust model stays implicit, and the next port mapping, debug compose override or network change reopens it silently. Rejected as the sole fix; kept as step 1.
- **mTLS between containers.** Strong, but it needs a CA, certificate issuance and rotation for every container and Aspire endpoint configuration. That is disproportionate for one trusted caller on one host.
- **JWT forwarding / YARP BFF (ADR-001 Options A and C).** Still blocked by the Blazor Server token problems ADR-001 documented, and much more work than a shared secret for the same threat model.
- **Strip `X-User-Roles` and look admin up in Keycloak per request.** Fixes only the admin bypass. User impersonation through `X-User-Id` remains, and every request gains a Keycloak round-trip.

## Consequences

**Good:**

- A LAN caller can no longer act as a user or an admin, or skip AI rate limits.
- The trust boundary is explicit and tested: a Unit test spoofs `X-User-Roles: admin` without the token and gets 401.
- The header parsing has one home.

**Bad:**

- **One more secret to provision.** A missing value fails startup outside Development, which is deliberate.
- **The token is shared, not per-user.** Whoever holds it can still assert any identity, so the Frontend remains fully trusted. This is the same trust as ADR-001, now behind a credential instead of a network assumption.
- **Ad-hoc operator calls get slightly harder:** no LAN port, and the token is required.
- **Out of scope here:** the Admin app is still published on the LAN (`ADMIN_HOST_PORT` 9082) with no in-app authentication and an allow-all Hangfire dashboard filter (`AllowAllAuthorizationFilter`). It is tracked as an open question in [specs/049](../../specs/049-mcp-server-external-agents/spec.md), because the MCP key-issuance page lives there.

## Revisit when

- ApiService gains a second caller that is not fully trusted to assert user identity: move to per-caller credentials or signed identity assertions.
- Blazor or ASP.NET Core makes user tokens reliably available to server-side HttpClients in Interactive Server mode: reconsider JWT forwarding (ADR-001 Option A).
- swdata moves to multiple hosts or an orchestrator with network policy or a service mesh: replace the shared token with mesh identity (mTLS).
