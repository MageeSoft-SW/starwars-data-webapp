# Contract: MCP tools

**Spec**: [../spec.md](../spec.md)

**Source of truth.** Every tool is the agents' own `AIFunction`, built by `AgentToolCatalog.BuildMcpTools`:

- names come from `ToolNames.cs`;
- descriptions come from the toolkit methods' `[Description]` attributes and `AgentToolCatalog.KeywordSearchDescription`;
- input schemas come from `AIFunctionFactory` via `ToolArgumentCoercion.Create`.

This file summarises them. During the build, a generated snapshot (`contracts/mcp-tools.snapshot.json`: name, description, inputSchema, outputSchema, annotations) is committed. The Unit test `McpToolContractTests` fails when the served `tools/list` differs from it, so any change to the external contract is a deliberate, reviewed edit.

**Annotations on every tool:**

```json
{ "readOnlyHint": true, "idempotentHint": true, "destructiveHint": false, "openWorldHint": false }
```

**Structured content.** `UseStructuredContent = true`. Each result carries `structuredContent` (the DTO, camelCase, nulls omitted) plus a text block holding the same JSON. The output schema comes from the DTO type in `src/StarWarsData.Services/AI/Toolkits/ToolkitDtos.cs`.

**Conventions shared by all tools:**

- **Years** are integers: negative = BBY, positive = ABY (`-19` = 19 BBY). Real-world dates use the CE year.
- **`continuity`** is optional: `Canon`, `Legends` or `Both`.
  - With no client default, omitting it means both, and a value narrows.
  - With a client default, `search_entities` and `get_entity_details` may widen with a `note`. Every other tool keeps the default and reports the ignored argument in `note` (ADR-013 clamp).
- **Lists** accept a JSON array, a bare scalar, or a comma-separated string.
- **`note`** in a result explains any fallback, clamp or truncation, and should be relayed.
- **Wiki URLs** (`wikiUrl`, `sectionUrl`) are the citations.
- **Limits** above the stated maximum are clamped, not rejected.

## Scope `swdata:kg.read`

### `search_entities`

Resolves entity names to knowledge-graph entities. Call it first for any named entity.

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| names | string[] | ✓ | | up to 8 names, as written |
| type | string | | | preferred node type, e.g. `Character`, `CelestialBody`; dropped with a note if it matches nothing |
| continuity | string | | | lookup continuity (may widen) |
| limit | int | | 5 | candidates per name, max 10 |

**Returns** `{ results: [{ name, matches: [{ pageId, name, type, continuity, match, about, startYear?, endYear?, wikiUrl?, members?[] }], note? }], note? }`

### `get_entity_details`

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| entityIds | int[] | ✓ | | pageIds, max 20 |
| continuity | string | | | lookup continuity; affects `relationshipCounts` only |

**Returns** `{ entities: [{ pageId, name, type, continuity, realm, properties: {label: [values]}, startYear?, endYear?, timeline?[], relationshipCounts?, wikiUrl?, enrichments?[] }], note? }`

### `get_relationships`

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| entityId | int | ✓ | | |
| mode | string | | `direct` | `direct`, `lineage`, `network` or `path` |
| labels | string[] | | | edge labels; see `describe_schema` |
| category | string | | | label category |
| targetEntityId | int | | | required for `path` |
| maxDepth | int | | | for `lineage`, `network` and `path` |
| yearFrom / yearTo | int | | | |
| viaType | string | | | |
| continuity | string | | | scoped |
| limit | int | | 40 | max 100 |

**Returns** `{ entityId, mode, total, entityName?, entityWikiUrl?, relationships?: {label: [{pageId, name, type, fromYear?, toYear?, wikiUrl?}]}, labelCounts?, chain?[], nodes?[], edges?[], connected?, path?[], constraintMet?, note? }`

### `find_entities_by_year`

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| year | int | ✓ | | |
| yearEnd | int | | | makes it a range |
| type | string | | | |
| semantic | string | | | dimension or `dimension.role`, e.g. `lifespan.end` |
| continuity | string | | | scoped |
| limit | int | | 20 | max 50 |

**Returns** `{ entities: [{ pageId, name, type, continuity?, years?, startYear?, endYear?, event?, wikiUrl? }], totalMatches, note? }`

### `get_galaxy_year`

| Param | Type | Req | Notes |
| --- | --- | --- | --- |
| year | int | ✓ | the client default continuity applies to events |

**Returns** `{ year?, yearDisplay?, era?, eraDescription?, territoryControl?: [{ region, factions: [{ faction, control, contested }] }], eventsOnMap?[≤30], totalEvents?, error?, nearestYears? }`

### `keyword_search`

| Param | Type | Req | Notes |
| --- | --- | --- | --- |
| query | string | ✓ | exact phrases, quotes, terms that aren't entity names |

**Returns** `{ markdown }`: up to 5 pages, each with title, source URL, infobox summary and content. Continuity is the client default, or none.

### `count_entities`

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| groupBy | string | ✓ | | a property, a relationship label, or `type` |
| entityType | string | | | |
| scopeEntityId | int | | | |
| scopeLabel | string | | | |
| linkedType | string | | | |
| limit | int | | 20 | max 50 |
| maxSources | int | | 3 | max 10 |
| continuity | string | | | scoped |

**Returns** `{ groupedBy, rows: [{ label, count, pageId?, type?, sources?[] }], total, suggestions?, note? }`

### `top_connected_entities`

| Param | Type | Req | Default |
| --- | --- | --- | --- |
| entityType | string | | |
| label | string | | |
| limit | int | | 20 |
| continuity | string | | scoped |

**Returns** `{ rows: [{ name, pageId, type, connections }], note? }`

### `count_by_year_range`

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| startYear | int | ✓ | | |
| endYear | int | ✓ | | |
| entityType | string | | | |
| semantic | string | | | |
| bucket | int | | 1 | widened automatically to stay at or under 200 buckets |
| continuity | string | | | scoped |

**Returns** `{ rows: [{ year, yearDisplay, count }], total, countedBy, suggestions?, note? }`

### `describe_schema`

No required parameters. Call it to learn types, labels and dated-event semantics before building filters.

| Param | Type | Notes |
| --- | --- | --- |
| entityType | string | |
| relatedType | string | |
| labels | string[] | max 12 |
| category | string | |
| continuity | string | scoped |

**Returns** `{ entityTypes?, labelCategories?, datedEvents?, entityType?, connectingLabels?, labels?[], conventions?, note? }`. `timelineCategories` is not included: the MCP catalog builds `KGAnalyticsToolkit` with `includeTimelineCategories: false`, like the Copilot.

## Scope `swdata:search.semantic`

### `semantic_search`

Each call costs one OpenAI embedding, and counts against the client's `semanticPerDay` cap and the global cap.

| Param | Type | Req | Default | Notes |
| --- | --- | --- | --- | --- |
| query | string | ✓ | | natural language; for why/how questions |
| type | string | | | |
| continuity | string | | | scoped |
| limit | int | | 5 | max 10 |

**Returns** `{ query, results: [{ pageId, title, heading, type, continuity, score, wikiUrl, sectionUrl, text(≤1500) }], totalResults, note? }`

**When a cap is reached** it returns a tool error result (`isError: true`) with:

```json
{ "error": "semantic_search_paused", "scope": "client" | "global", "resumesAt": "2026-12-22T00:00:00Z" }
```

## Server identity and instructions

Returned by `server/discover`, and by `initialize` for legacy clients.

- `serverInfo`: `{ "name": "swdata", "title": "swdata.ai Star Wars knowledge", "version": "<assembly informational version>" }`
- `capabilities`: `{ "tools": {} }`
- `instructions`, kept to five lines or fewer, with data and convention facts only (ADR-015), no routing rules:

> Star Wars knowledge from swdata.ai: a knowledge graph built from Wookieepedia infoboxes (Canon and Legends), article search, and a galaxy map by year. Years are integers: negative = BBY, positive = ABY. Resolve names with search_entities before using pageIds elsewhere; describe_schema lists types and relationship labels. Results carry wikiUrl links for citation and a `note` when something was clamped or fell back.
