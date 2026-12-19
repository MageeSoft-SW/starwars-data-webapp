using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Holocron;

namespace StarWarsData.Services.AI.Agents.Holocron;

/// <summary>Pure pieces of the comparison, kept separate so they are unit-testable without Mongo.</summary>
public static class HolocronAdditionsMath
{
    public const string PercentageNote =
        "Percent = additional ÷ baseline, where the baseline is the count of the same thing in the base knowledge graph (before Holocron). It is an increase over the baseline, not a share of the combined total.";

    /// <summary>Additional ÷ baseline as a percentage; null when there is no baseline to divide by.</summary>
    public static double? Percent(long additional, long baseline) => baseline <= 0 ? null : Math.Round(additional * 100.0 / baseline, 2);

    public static string EdgeKey(int fromId, int toId, string label) => $"{fromId}|{toId}|{label}";

    /// <summary>
    /// The edge keys an existing base edge makes redundant: itself, and — because edges are stored once with
    /// a reverse label — the same fact read from the other end.
    /// </summary>
    public static IEnumerable<string> EquivalentEdgeKeys(int fromId, int toId, string label, string? reverseLabel)
    {
        yield return EdgeKey(fromId, toId, label);
        yield return EdgeKey(toId, fromId, label);
        if (!string.IsNullOrEmpty(reverseLabel))
        {
            yield return EdgeKey(toId, fromId, reverseLabel);
            yield return EdgeKey(fromId, toId, reverseLabel);
        }
    }
}

/// <summary>
/// Read-only comparison of what the Holocron's article-derived enrichments add on top of the
/// infobox-derived base graph: edges that do not exist in <c>kg.edges</c> and properties a node's
/// infobox never had. Everything is deduplicated by target (several enrichment rows for the same
/// edge or attribute count once) and re-checked against the current base graph, so an edge or
/// attribute the base later gained is no longer counted as an addition.
/// </summary>
public sealed class HolocronAdditionsService
{
    const int BatchSize = 500;
    const int TopN = 8;
    static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    readonly IMongoCollection<BsonDocument> _nodeEnrichments;
    readonly IMongoCollection<BsonDocument> _edgeEnrichments;
    readonly IMongoCollection<BsonDocument> _nodes;
    readonly IMongoCollection<BsonDocument> _edges;
    readonly IMemoryCache _cache;

    public HolocronAdditionsService(IMongoClient mongoClient, IOptions<SettingsOptions> settings, IMemoryCache cache)
    {
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _nodeEnrichments = db.GetCollection<BsonDocument>(Collections.KgEnrichments);
        _edgeEnrichments = db.GetCollection<BsonDocument>(Collections.KgEdgeEnrichments);
        _nodes = db.GetCollection<BsonDocument>(Collections.KgNodes);
        _edges = db.GetCollection<BsonDocument>(Collections.KgEdges);
        _cache = cache;
    }

    /// <summary>Normalises the site filter: only Canon/Legends narrow the comparison; anything else means both.</summary>
    public static string? NormalizeContinuity(string? continuity) => Enum.TryParse<Continuity>(continuity, true, out var c) && c is Continuity.Canon or Continuity.Legends ? c.ToString() : null;

    public Task<HolocronAdditionsSummary> GetAsync(string? continuity, CancellationToken ct)
    {
        var filter = NormalizeContinuity(continuity);
        return _cache.GetOrCreateAsync($"holocron-additions:{filter ?? "all"}", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            return ComputeAsync(filter, ct);
        })!;
    }

    async Task<HolocronAdditionsSummary> ComputeAsync(string? continuity, CancellationToken ct)
    {
        var edgesTask = ComputeEdgesAsync(continuity, ct);
        var attributesTask = ComputeAttributesAsync(continuity, ct);
        var refinementsTask = ComputeRefinementsAsync(ct);
        var latestTask = LatestAsync(ct);
        await Task.WhenAll(edgesTask, attributesTask, refinementsTask, latestTask);

        return new HolocronAdditionsSummary(continuity, DateTime.UtcNow, latestTask.Result, edgesTask.Result, attributesTask.Result, refinementsTask.Result, HolocronAdditionsMath.PercentageNote);
    }

    static BsonDocument ActiveAdd => new() { ["status"] = "Active", ["operation"] = "Add" };

    // ── Edges ────────────────────────────────────────────────────────────

    async Task<HolocronAdditionMetric> ComputeEdgesAsync(string? continuity, CancellationToken ct)
    {
        // One row per distinct edge, however many Active enrichment rows describe it.
        var distinct = await _edgeEnrichments
            .Aggregate()
            .Match(ActiveAdd)
            .Group(
                new BsonDocument
                {
                    ["_id"] = new BsonDocument
                    {
                        ["f"] = "$fromId",
                        ["t"] = "$toId",
                        ["l"] = "$label",
                    },
                    ["rows"] = new BsonDocument("$sum", 1),
                }
            )
            .ToListAsync(ct);

        var triples = distinct.Select(d => (From: d["_id"]["f"].ToInt32(), To: d["_id"]["t"].ToInt32(), Label: d["_id"]["l"].AsString, Rows: d["rows"].ToInt32())).ToList();
        var rowCount = triples.Sum(t => t.Rows);

        var additional = new List<(int From, int To, string Label)>();
        foreach (var batch in triples.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();

            // Edges already in the base graph, in either direction / either label.
            var existing = new HashSet<string>(StringComparer.Ordinal);
            var clauses = batch.SelectMany(t =>
                new[]
                {
                    new BsonDocument
                    {
                        ["fromId"] = t.From,
                        ["toId"] = t.To,
                        ["label"] = t.Label,
                    },
                    new BsonDocument
                    {
                        ["fromId"] = t.To,
                        ["toId"] = t.From,
                        ["label"] = t.Label,
                    },
                    new BsonDocument
                    {
                        ["fromId"] = t.To,
                        ["toId"] = t.From,
                        ["reverseLabel"] = t.Label,
                    },
                    new BsonDocument
                    {
                        ["fromId"] = t.From,
                        ["toId"] = t.To,
                        ["reverseLabel"] = t.Label,
                    },
                }
            );
            var found = await _edges
                .Find(new BsonDocument("$or", new BsonArray(clauses)))
                .Project(
                    new BsonDocument
                    {
                        ["fromId"] = 1,
                        ["toId"] = 1,
                        ["label"] = 1,
                        ["reverseLabel"] = 1,
                    }
                )
                .ToListAsync(ct);
            foreach (var e in found)
            {
                foreach (
                    var key in HolocronAdditionsMath.EquivalentEdgeKeys(
                        e["fromId"].ToInt32(),
                        e["toId"].ToInt32(),
                        e["label"].AsString,
                        e.GetValue("reverseLabel", BsonNull.Value) is { IsString: true } r ? r.AsString : null
                    )
                )
                    existing.Add(key);
            }

            // The edge's realm follows its source node, which must still exist.
            var fromIds = batch.Select(t => t.From).Distinct().ToList();
            var nodeFilter = new BsonDocument("_id", new BsonDocument("$in", new BsonArray(fromIds)));
            if (continuity is not null)
                nodeFilter["continuity"] = continuity;
            var inScope = (await _nodes.Find(nodeFilter).Project(new BsonDocument("_id", 1)).ToListAsync(ct)).Select(n => n["_id"].ToInt32()).ToHashSet();

            additional.AddRange(batch.Where(t => inScope.Contains(t.From) && !existing.Contains(HolocronAdditionsMath.EdgeKey(t.From, t.To, t.Label))).Select(t => (t.From, t.To, t.Label)));
        }

        var baselineFilter = continuity is null ? new BsonDocument() : new BsonDocument("continuity", continuity);
        var baseline = continuity is null ? await _edges.EstimatedDocumentCountAsync(cancellationToken: ct) : await _edges.CountDocumentsAsync(baselineFilter, cancellationToken: ct);

        var top = additional
            .GroupBy(a => a.Label, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(TopN)
            .Select(g => new HolocronAdditionBreakdownRow(g.Key, g.Count()))
            .ToList();

        return new HolocronAdditionMetric(
            additional.Count,
            rowCount,
            baseline,
            "edges in the base knowledge graph (kg.edges)" + (continuity is null ? "" : $", {continuity} only"),
            HolocronAdditionsMath.Percent(additional.Count, baseline),
            top
        );
    }

    // ── Attributes ───────────────────────────────────────────────────────

    async Task<HolocronAdditionMetric> ComputeAttributesAsync(string? continuity, CancellationToken ct)
    {
        var distinct = await _nodeEnrichments
            .Aggregate()
            .Match(ActiveAdd)
            .Group(
                new BsonDocument
                {
                    ["_id"] = new BsonDocument { ["p"] = "$pageId", ["f"] = "$fieldPath" },
                    ["rows"] = new BsonDocument("$sum", 1),
                }
            )
            .ToListAsync(ct);

        var pairs = distinct.Select(d => (PageId: d["_id"]["p"].ToInt32(), Field: d["_id"]["f"].AsString, Rows: d["rows"].ToInt32())).ToList();
        var rowCount = pairs.Sum(p => p.Rows);

        var additional = new List<(int PageId, string Field)>();
        foreach (var batch in pairs.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var ids = batch.Select(p => p.PageId).Distinct().ToList();
            var filter = new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids)));
            if (continuity is not null)
                filter["continuity"] = continuity;

            // Only the names of properties that actually hold a value — never the values.
            var nodes = await _nodes
                .Aggregate()
                .Match(filter)
                .Project(
                    new BsonDocument
                    {
                        ["keys"] = new BsonDocument(
                            "$map",
                            new BsonDocument
                            {
                                ["input"] = new BsonDocument(
                                    "$filter",
                                    new BsonDocument
                                    {
                                        ["input"] = new BsonDocument("$objectToArray", new BsonDocument("$ifNull", new BsonArray { "$properties", new BsonDocument() })),
                                        ["cond"] = new BsonDocument("$gt", new BsonArray { new BsonDocument("$size", new BsonDocument("$ifNull", new BsonArray { "$$this.v", new BsonArray() })), 0 }),
                                    }
                                ),
                                ["in"] = "$$this.k",
                            }
                        ),
                    }
                )
                .ToListAsync(ct);
            var keysByPage = nodes.ToDictionary(n => n["_id"].ToInt32(), n => n["keys"].AsBsonArray.Select(k => k.AsString).ToHashSet(StringComparer.Ordinal));

            additional.AddRange(batch.Where(p => keysByPage.TryGetValue(p.PageId, out var keys) && !keys.Contains(p.Field)).Select(p => (p.PageId, p.Field)));
        }

        // Baseline: how many (node, property) pairs the base graph holds, counted the same way.
        var baselinePipeline = _nodes.Aggregate();
        if (continuity is not null)
            baselinePipeline = baselinePipeline.Match(new BsonDocument("continuity", continuity));
        var baselineDoc = await baselinePipeline
            .Group(
                new BsonDocument
                {
                    ["_id"] = BsonNull.Value,
                    ["n"] = new BsonDocument("$sum", new BsonDocument("$size", new BsonDocument("$objectToArray", new BsonDocument("$ifNull", new BsonArray { "$properties", new BsonDocument() })))),
                }
            )
            .FirstOrDefaultAsync(ct);
        var baseline = baselineDoc is null ? 0L : baselineDoc["n"].ToInt64();

        var top = additional
            .GroupBy(a => a.Field, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(TopN)
            .Select(g => new HolocronAdditionBreakdownRow(g.Key, g.Count()))
            .ToList();

        return new HolocronAdditionMetric(
            additional.Count,
            rowCount,
            baseline,
            "infobox attributes in the base knowledge graph (kg.nodes properties, one per node and property name)" + (continuity is null ? "" : $", {continuity} only"),
            HolocronAdditionsMath.Percent(additional.Count, baseline),
            top
        );
    }

    // ── Refinements (not additions) ──────────────────────────────────────

    async Task<HolocronRefinementCounts> ComputeRefinementsAsync(CancellationToken ct)
    {
        var augment = await DistinctCountAsync(_nodeEnrichments, "Augment", new BsonDocument { ["p"] = "$pageId", ["f"] = "$fieldPath" }, ct);
        var annotate = await DistinctCountAsync(
            _edgeEnrichments,
            "Annotate",
            new BsonDocument
            {
                ["f"] = "$fromId",
                ["t"] = "$toId",
                ["l"] = "$label",
            },
            ct
        );
        var fillGap = await DistinctCountAsync(
            _edgeEnrichments,
            "FillGap",
            new BsonDocument
            {
                ["f"] = "$fromId",
                ["t"] = "$toId",
                ["l"] = "$label",
            },
            ct
        );
        return new HolocronRefinementCounts(augment, annotate, fillGap);
    }

    static async Task<int> DistinctCountAsync(IMongoCollection<BsonDocument> collection, string operation, BsonDocument key, CancellationToken ct)
    {
        var rows = await collection.Aggregate().Match(new BsonDocument { ["status"] = "Active", ["operation"] = operation }).Group(new BsonDocument { ["_id"] = key }).Count().FirstOrDefaultAsync(ct);
        return rows is null ? 0 : (int)rows.Count;
    }

    async Task<DateTime?> LatestAsync(CancellationToken ct)
    {
        var sort = Builders<BsonDocument>.Sort.Descending("createdAt");
        var n = await _nodeEnrichments.Find(new BsonDocument("status", "Active")).Sort(sort).Project(new BsonDocument("createdAt", 1)).FirstOrDefaultAsync(ct);
        var e = await _edgeEnrichments.Find(new BsonDocument("status", "Active")).Sort(sort).Project(new BsonDocument("createdAt", 1)).FirstOrDefaultAsync(ct);
        var dates = new[] { n, e }.Where(d => d is not null && d.Contains("createdAt")).Select(d => d!["createdAt"].ToUniversalTime()).ToList();
        return dates.Count == 0 ? null : dates.Max();
    }
}
