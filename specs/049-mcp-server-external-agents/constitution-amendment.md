# Proposed constitution amendment: v2.1.0 → v2.2.0

**Spec**: [spec.md](spec.md) · **Status**: Applied 2026-12-13 (constitution v2.2.0). Originally proposed as not yet applied to `.specify/memory/constitution.md`. It gets applied, with the CLAUDE.md rows, in the build PR once the owner approves.

**Bump: MINOR.** Two things are materially expanded: the Authentication constraint, and a new bounded clause in Principle VII. No principle is removed or redefined.

**Version footer.** The current footer reads `2.0.0`, but the Sync Impact Report already records 2.0.0 → 2.1.0 (Principle VIII). This amendment corrects the footer to `2.2.0`, with `Last Amended` set to the apply date.

## 1. Architecture Constraints — replace the Authentication bullet

**Current:**

> - **Authentication**: Keycloak OIDC on the Frontend. The API is internal-only; user identity is forwarded via the `X-User-Id` header set by a `DelegatingHandler` from the authenticated `ClaimsPrincipal`. Rationale in [eng/adr/001-internal-api-auth.md](../../eng/adr/001-internal-api-auth.md).

**Proposed:**

> - **Authentication**:
>   - **Users** sign in with Keycloak OIDC on the Frontend.
>   - **ApiService is internal-only.** It publishes no host port, and it accepts only requests carrying the internal service token (`X-Internal-Token`). User identity (`X-User-Id`, `X-User-Roles`) is trusted only on such requests, and is read through `IInternalCaller`. Rationale in [eng/adr/017-internal-api-service-token.md](../../eng/adr/017-internal-api-service-token.md), which supersedes ADR-001.
>   - **The only public machine surface is the McpServer** (`/mcp`, [eng/adr/016-public-mcp-server-for-external-agents.md](../../eng/adr/016-public-mcp-server-for-external-agents.md)). Every request MUST carry an owner-issued per-client API key. Requests on the public route MUST also pass Cloudflare Access.
>   - **The McpServer exposes read-only data tools only.** They come from `AgentToolCatalog.BuildMcpTools`. It has no anonymous tier and no chat-model usage.
>   - **New public endpoints** on any service require a new ADR.

## 2. Principle VII — add a second documented exemption

Insert this after the existing ADR-009 *Documented exemption* paragraph:

> **Documented exemption — MCP tools**: the McpServer ([eng/adr/016-public-mcp-server-for-external-agents.md](../../eng/adr/016-public-mcp-server-for-external-agents.md)) has no Frontend and therefore no `GlobalFilterService`.
>
> - **Continuity** is the tool's `continuity` argument, or the calling client's configured default. The default is applied with the same clamp semantics as a site filter (ADR-013): lookups may widen with a note, and nothing else does.
> - **Results** still carry `continuity` per item.
>
> This carve-out covers machine clients of `/mcp` only. It does NOT generalise to Frontend pages or ApiService endpoints.

## 3. Sync Impact Report (to prepend)

```text
Version change: 2.1.0 → 2.2.0 (MINOR — Authentication constraint expanded; Principle VII
gains a bounded MCP exemption; footer version corrected from the stale 2.0.0)
Modified principles:
  - VII. Global Filter Respect — new "Documented exemption — MCP tools" (ADR-016)
Modified sections:
  - Architecture Constraints → Authentication: ApiService internal + service token (ADR-017,
    supersedes ADR-001); McpServer is the sole public machine surface with per-client keys and
    Cloudflare Access (ADR-016)
Added sections: (none)
Removed sections: (none)
Templates requiring updates:
  - .specify/templates/plan-template.md ⚠ pending (Constitution Check gates remain placeholder)
  - .specify/templates/spec-template.md ✅ no change
  - .specify/templates/tasks-template.md ✅ no change
Follow-up TODOs:
  - CLAUDE.md Authoritative References: replace the ADR-001 "Internal API auth" row with ADR-017;
    add an ADR-016 / specs/049 "MCP server" row.
  - eng/adr/001-internal-api-auth.md → Status: Superseded, Superseded by: ADR-017.
```

## 4. CLAUDE.md rows (applied with the amendment)

| Subject | Where the rule/design lives | One-line restatement |
| --- | --- | --- |
| Internal API auth | [eng/adr/017-internal-api-service-token.md](eng/adr/017-internal-api-service-token.md) (supersedes ADR-001) | ApiService publishes no host port and requires `X-Internal-Token`; identity headers are trusted only through `IInternalCaller`. |
| MCP server for external agents | [eng/adr/016-public-mcp-server-for-external-agents.md](eng/adr/016-public-mcp-server-for-external-agents.md) + [specs/049-mcp-server-external-agents/spec.md](specs/049-mcp-server-external-agents/spec.md) | Separate stateless `McpServer` at `/mcp` (MCP 2026-07-28 plus legacy `initialize`). It serves the 11 shared data tools from `AgentToolCatalog.BuildMcpTools` and no others. Every request needs an owner-issued API key, and the public route also needs Cloudflare Access. Per-client limits, `semantic_search` caps, and a metadata-only `admin.mcp_audit`. The tool contract is snapshot-tested; changing a shared tool description changes the external contract. |
