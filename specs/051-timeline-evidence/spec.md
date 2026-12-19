# Character timeline evidence

Status: Implemented for #84. See [ADR-012](../../eng/adr/012-per-surface-openai-model-and-reasoning-effort-policy.md) and [agent answer quality](../046-agent-answer-quality/spec.md).

Readers should be able to check a headline against a specific passage, follow the article and distinguish the circumstances, significance and consequences of an event. Switching on context and evidence must use only the loaded timeline. An event filter must leave the source numbers unchanged.

## Plan and acceptance

- Keep the existing discovery limits, batching, continuity filter, checkpoint and per-character cache. Extract a short quote instead of asking the model to generate URLs. Accept a 20–180 character exact match in the named batch page's article or infobox. This verifies provenance only. A reader must still judge whether the excerpt supports the claim.
- Prefer evidence when collapsing duplicate headlines. Ask the existing review call to select indices within 8,192 output tokens including reasoning. Reuse the extracted fields unchanged. This trades the ability to rewrite dates or merge prose for traceability. Unknown indices fail review before persistence.
- Link a headline only when the title and URL resolve to the same discovered HTTPS Wookieepedia article and a matched excerpt is present. Keep old timelines readable, with plain source labels until normal regeneration. Do not backfill or regenerate on view.
- Exercise the extraction, BSON checkpoint round trip, review and source numbering in unit tests. For a live dry run use the Agent-tier CharacterTimeline_DryRun_ProducesEvents test on Rotta and Aach Een. Compare evidence and context coverage, dates, batch failures and tokens to the previous workflow before raising budgets.
