using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services;

public sealed class CharacterTimelineToolkit(Func<int, CancellationToken, Task<CharacterTimeline?>> readTimeline, IToolFilterContext? filterContext = null)
{
    const int EventsPerCall = 30;

    public AIFunction AsAIFunction(JsonSerializerOptions serializerOptions) =>
        AIFunctionFactory.Create(GetCharacterTimelineAsync, ToolNames.CharacterTimelines.GetCharacterTimeline, serializerOptions: serializerOptions);

    [Description(
        "Read a character's saved biography timeline, with chronological events and source articles. Use for questions about a character's life, milestones, or sequence of events. Resolve names with search_entities first. Cite an event's sourcePage when it has evidence; otherwise attribute the event to the saved timeline and treat sourcePage as further reading. If unavailable, use get_entity_details or semantic_search. Use nextOffset for more events when needed."
    )]
    async Task<object> GetCharacterTimelineAsync(
        [Description("The character's knowledge graph pageId.")] int pageId,
        [Description("Canon or Legends when explicitly requested. Omit to use the site filter.")] string? continuity = null,
        [Description("Event offset. Omit to start at the beginning, or pass the previous result's nextOffset.")] int offset = 0,
        CancellationToken ct = default
    )
    {
        if (pageId <= 0 || offset < 0)
            return new { found = false, note = "Use a positive character pageId and a nonnegative offset." };

        var scope = filterContext.ResolveContinuity(continuity, ContinuityUse.Lookup);
        var timeline = await readTimeline(pageId, ct);
        if (timeline is null || (scope.Filter is { } filter && filter != timeline.Continuity))
            return new { found = false, note = scope.WithPolicyNote("No saved character timeline is available for this pageId in the requested continuity.") };

        var events = timeline
            .Events.Order()
            .Skip(offset)
            .Take(EventsPerCall)
            .Select(evt =>
            {
                var sourceNumber = timeline.ArticleSourceNumber(evt);
                return new
                {
                    evt.EventType,
                    evt.Description,
                    evt.Narrative,
                    evt.Year,
                    demarcation = evt.Demarcation.ToString(),
                    evt.DateDescription,
                    evt.InferredYear,
                    inferredDemarcation = evt.InferredYear.HasValue ? evt.InferredDemarcation.ToString() : null,
                    evt.Location,
                    sourcePage = sourceNumber > 0 ? timeline.Sources[sourceNumber - 1] : null,
                    evidence = sourceNumber > 0 && !string.IsNullOrWhiteSpace(evt.Evidence) ? evt.Evidence : null,
                };
            })
            .ToArray();
        var totalEvents = timeline.Events.Count;
        return new
        {
            found = true,
            pageId = timeline.CharacterPageId,
            title = timeline.CharacterTitle,
            wikiUrl = timeline.CharacterWikiUrl,
            continuity = timeline.Continuity.ToString(),
            timelineUrl = $"/character-timelines/{timeline.CharacterPageId}",
            totalEvents,
            nextOffset = offset < totalEvents - events.Length ? (int?)(offset + events.Length) : null,
            events,
            note = scope.PolicyNote,
        };
    }
}
