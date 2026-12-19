using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// SP-4 global tool: open the galaxy-map timeline at a requested year from any page. The page's own
/// <c>galaxy_map_*</c> tools only exist once the map is mounted, so this one navigates (or just
/// re-targets the map when it is already open) and the map selects the year on load.
/// </summary>
public sealed class GalaxyTimelineToolFactory : IGlobalCopilotToolFactory
{
    const string ModelFacingDescription = """
        Open the galaxy map in Timeline mode at a galactic year, showing that year's territory
        control and events. Works from any page. Use when the user asks to see the galaxy, a map
        or territories "in", "at" or "during" a year (e.g. "show me 382 BBY").

        Arguments: `year` is the number the user said and `era` is "BBY" (before the Battle of
        Yavin) or "ABY" (after it), e.g. year 382 with era BBY. Without `era`, `year` must be signed
        (BBY negative). Year 0 is the Battle of Yavin. If the year has no data the map selects the
        closest year that has data, and says so on the page.

        After this tool returns, narrate ONE short sentence. Do NOT echo the tool name.
        """;

    readonly NavigationManager _navigation;
    readonly JsonSerializerOptions _serializerOptions;

    public GalaxyTimelineToolFactory(NavigationManager navigation, IOptions<JsonOptions> jsonOptions)
    {
        _navigation = navigation;
        _serializerOptions = jsonOptions.Value.SerializerOptions;
    }

    public PageAction CreateAction()
    {
        var tool = AIFunctionFactory.Create(OpenGalaxyTimeline, ToolNames.Sp4OpenGalaxyTimeline, ModelFacingDescription, serializerOptions: _serializerOptions);
        return new PageAction(tool, Label: "Open the galaxy timeline at a year", Example: "show me 382 BBY please");
    }

    string OpenGalaxyTimeline(int year, string? era = null)
    {
        if (!GalaxyTimelineNavigation.TryToSignedYear(year, era, out var signed, out var error))
            return $"Did not open the timeline: {error}";

        _navigation.NavigateTo(GalaxyTimelineNavigation.BuildUrl(signed, Guid.NewGuid().ToString("N")[..8]));
        return $"Opening the galaxy map timeline at {GalaxyTimelineNavigation.Format(signed)}. The map selects that year once it loads (or the closest year with data, and the page says so); the year range is checked there.";
    }
}
