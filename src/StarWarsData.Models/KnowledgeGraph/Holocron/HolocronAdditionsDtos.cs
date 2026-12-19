namespace StarWarsData.Models.Holocron;

/// <summary>One row of a "top labels / attributes" breakdown.</summary>
public sealed record HolocronAdditionBreakdownRow(string Name, int Count);

/// <summary>
/// A count of Holocron-added things compared with the baseline they add to. <see cref="Baseline"/> is
/// what <see cref="Percent"/> divides by — the label says so explicitly in the UI.
/// </summary>
public sealed record HolocronAdditionMetric(int Additional, int EnrichmentRows, long Baseline, string BaselineDescription, double? Percent, IReadOnlyList<HolocronAdditionBreakdownRow> Top);

/// <summary>Counts of other Active enrichments that refine existing data and are NOT counted as additions.</summary>
public sealed record HolocronRefinementCounts(int ExtraValuesOnExistingAttributes, int AnnotatedEdges, int EdgeYearsFilled);

public sealed record HolocronAdditionsSummary(
    string? Continuity,
    string? Realm,
    DateTime GeneratedAt,
    DateTime? LatestEnrichmentAt,
    HolocronAdditionMetric Edges,
    HolocronAdditionMetric Attributes,
    HolocronRefinementCounts Refinements,
    string PercentageNote
);
