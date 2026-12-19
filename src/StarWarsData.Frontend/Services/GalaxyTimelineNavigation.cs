using System.Globalization;

namespace StarWarsData.Frontend.Services;

/// <summary>How a requested galactic year maps onto the years the timeline actually has.</summary>
public enum TimelineYearOutcome
{
    /// <summary>The requested year has data and is now selected.</summary>
    Exact,

    /// <summary>The year is inside the covered range but has no data; the closest year with data is selected.</summary>
    Nearest,

    /// <summary>The year is outside the range the timeline covers; nothing is selected.</summary>
    OutOfRange,

    /// <summary>The timeline has no years to select from (not loaded, or everything filtered out).</summary>
    NoData,
}

/// <summary>A year request in the page URL. <see cref="RequestId"/> distinguishes repeated requests for the same year.</summary>
public sealed record TimelineLink(int Year, string? RequestId);

/// <summary>Steps the page takes for a resolved year request.</summary>
public sealed record TimelineApplyPlan(int? Year, bool SwitchToTimeline, bool ReloadYear);

public sealed record TimelineYearResolution(TimelineYearOutcome Outcome, int? Year, string Message)
{
    public bool Selected => Year is not null;
}

/// <summary>
/// Galactic-year handling shared by the SP-4 timeline tool and the galaxy-map page. Years are signed
/// integers everywhere in the data: BBY is negative, ABY positive, 0 is the Battle of Yavin.
/// </summary>
public static class GalaxyTimelineNavigation
{
    /// <summary>Generous upper bound on a spoken year before we reject it as garbage.</summary>
    public const int MaxMagnitude = 1_000_000;

    public const string Route = "/galaxy-map";

    // long: Math.Abs(int.MinValue) overflows, and a direct URL can carry any int.
    public static string Format(int year) => year <= 0 ? $"{Math.Abs((long)year)} BBY" : $"{year} ABY";

    /// <summary>
    /// Turns what the user said ("382" + "BBY") into the signed year the data uses. With no era the
    /// year is taken as already signed (negative = BBY). An era requires a non-negative magnitude.
    /// </summary>
    public static bool TryToSignedYear(int year, string? era, out int signedYear, out string error)
    {
        signedYear = 0;
        error = "";
        if (Math.Abs((long)year) > MaxMagnitude)
        {
            error = $"Year {year} is not a plausible galactic year.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(era))
        {
            signedYear = year;
            return true;
        }

        var e = era.Trim().Replace(".", "", StringComparison.Ordinal).ToUpperInvariant();
        if (e is not ("BBY" or "ABY"))
        {
            error = $"Unknown era '{era}'. Use BBY (before the Battle of Yavin) or ABY (after it).";
            return false;
        }

        if (year < 0)
        {
            error = $"With era {e} pass the plain number of years (e.g. year 382, era BBY), not a negative one.";
            return false;
        }

        signedYear = e == "BBY" ? -year : year;
        return true;
    }

    /// <summary>
    /// Picks the year to select. <paramref name="available"/> is the list the page can actually show
    /// (after continuity/lens filters); <paramref name="minYear"/>/<paramref name="maxYear"/> the
    /// covered range from the overview document.
    /// </summary>
    public static TimelineYearResolution Resolve(int requested, IReadOnlyList<int> available, int minYear, int maxYear)
    {
        if (available.Count == 0)
            return new(TimelineYearOutcome.NoData, null, "The timeline has no years to show right now (it may still be loading, or the current Canon/Legends filter hides them).");

        if (requested < minYear || requested > maxYear)
            return new(TimelineYearOutcome.OutOfRange, null, $"{Format(requested)} is outside the timeline, which covers {Format(minYear)} to {Format(maxYear)}.");

        foreach (var y in available)
        {
            if (y == requested)
                return new(TimelineYearOutcome.Exact, y, $"Selected {Format(y)}.");
        }

        var nearest = available.OrderBy(y => Math.Abs((long)y - requested)).ThenBy(y => y).First();
        return new(TimelineYearOutcome.Nearest, nearest, $"{Format(requested)} has no data on the timeline; selected the closest year with data, {Format(nearest)}.");
    }

    /// <summary>
    /// Route the page understands: timeline mode with the year pre-selected. <paramref name="requestId"/>
    /// makes each call a distinct URL, so asking for the same year again (after the user moved the
    /// timeline by hand) is still seen as a new request.
    /// </summary>
    public static string BuildUrl(int signedYear, string? requestId = null) =>
        $"{Route}?mode=timeline&year={signedYear.ToString(CultureInfo.InvariantCulture)}" + (string.IsNullOrEmpty(requestId) ? "" : $"&req={Uri.EscapeDataString(requestId)}");

    /// <summary>The timeline request carried by the page's query string, or null when it carries none.</summary>
    public static TimelineLink? TryParseLink(string? mode, int? year, string? requestId) =>
        string.Equals(mode, "timeline", StringComparison.OrdinalIgnoreCase) && year is int y ? new TimelineLink(y, string.IsNullOrEmpty(requestId) ? null : requestId) : null;

    /// <summary>
    /// What to do with a resolved year. A year that cannot be selected (outside the range, or no data)
    /// changes nothing — in particular it never switches to the timeline to show a default year. A
    /// selected year switches to the timeline, or reloads it when it is already showing (the user may have
    /// moved to another year, and the same URL must still land on the requested one).
    /// </summary>
    public static TimelineApplyPlan PlanApply(TimelineYearResolution resolution, bool alreadyTimeline) =>
        new(resolution.Year, SwitchToTimeline: resolution.Selected && !alreadyTimeline, ReloadYear: resolution.Selected && alreadyTimeline);
}
