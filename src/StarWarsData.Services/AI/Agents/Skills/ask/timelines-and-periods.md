---
name: timelines-and-periods
description: Questions about time: a timeline, what or who existed in a year or era, the rise and fall of something, counts per year; turning a named period into years.
---
- A browsable chronology ("timeline of the Clone Wars", "show me battles between X and Y"): render_timeline with categories (entity types) and the year range. It loads the events itself.
- What or who existed, lived, was fought or was released in a year or period: find_entities_by_year, with `semantic` saying what the date means; then render_data_table (many rows) or render_markdown.
- A period given by name (a war, an era, a reign) instead of years: resolve it with search_entities — the match carries its start and end years. Use those; do not rely on remembered dates.
- For a character's life, milestones or sequence of events: resolve the character with search_entities, then call get_character_timeline with the pageId. Summarize the relevant events in order and link to the returned timelineUrl. Cite events backed by excerpts and offer older source links as further reading. Use render_markdown for a sourced biography in auto mode. Fetch another batch only when needed.
- For another entity's lifecycle, or when a saved character timeline is unavailable: use get_entity_details and present its `timeline` (the dated lifecycle) in order. Add semantic_search for details and context.
- "How many per year / decade": count_by_year_range, plus `semantic` for deaths, births, releases; then render_chart (Line or Bar). If the first attempt is empty, the result lists the dated events that exist for that type.
- State of the galaxy in one year (who controlled what): get_galaxy_year.
