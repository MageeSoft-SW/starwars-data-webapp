using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Holocron;
using StarWarsData.Services.KnowledgeGraph;
using ContinuityKind = StarWarsData.Models.Entities.Continuity;
using RealmKind = StarWarsData.Models.Entities.Realm;

namespace StarWarsData.Services.AI.Agents.Holocron;

/// <summary>
/// The site filter applied to every number on the additions page: enrichment rows, additions,
/// refinements, the latest timestamp and the baselines all use this one scope, so they always
/// describe the same slice of the graph. A node is in scope when its continuity equals the selected
/// one (no selection = any) and its realm is the selected realm or Unknown (the same rule as every
/// other global-filter read). An edge enrichment is in scope when its SOURCE node matches both and
/// its target matches the realm — the denormalised <c>kg.edges</c> fields it is compared with
/// (<c>continuity</c> from the source article, <c>fromRealm</c>/<c>toRealm</c>) follow the same rule.
/// </summary>
public sealed record HolocronAdditionsScope(string? Continuity, string? Realm)
{
    public static readonly HolocronAdditionsScope All = new(null, null);

    /// <summary>Only Canon/Legends narrow the continuity; anything else means both.</summary>
    public static string? NormalizeContinuity(string? continuity) =>
        Enum.TryParse<ContinuityKind>(continuity, true, out var c) && c is ContinuityKind.Canon or ContinuityKind.Legends ? c.ToString() : null;

    /// <summary>Only Star Wars/Real narrow the realm; Unknown or anything else means both.</summary>
    public static string? NormalizeRealm(string? realm) => Enum.TryParse<RealmKind>(realm, true, out var r) && r is RealmKind.Starwars or RealmKind.Real ? r.ToString() : null;

    public static HolocronAdditionsScope Create(string? continuity, string? realm) => new(NormalizeContinuity(continuity), NormalizeRealm(realm));

    public string CacheKey => $"holocron-additions:{Continuity ?? "all"}:{Realm ?? "all"}";

    public bool IsUnfiltered => Continuity is null && Realm is null;

    public bool ContinuityMatches(string? nodeContinuity) => Continuity is null || string.Equals(nodeContinuity, Continuity, StringComparison.OrdinalIgnoreCase);

    /// <summary>A node with no realm recorded is Unknown, and Unknown is never hidden by the realm filter.</summary>
    public bool RealmMatches(string? nodeRealm) =>
        Realm is null
        || string.IsNullOrEmpty(nodeRealm)
        || string.Equals(nodeRealm, nameof(RealmKind.Unknown), StringComparison.OrdinalIgnoreCase)
        || string.Equals(nodeRealm, Realm, StringComparison.OrdinalIgnoreCase);

    public bool NodeInScope(string? nodeContinuity, string? nodeRealm) => ContinuityMatches(nodeContinuity) && RealmMatches(nodeRealm);

    /// <summary>The <c>kg.nodes</c> filter equivalent of <see cref="NodeInScope"/>.</summary>
    public BsonDocument NodeFilter()
    {
        var filter = new BsonDocument();
        if (Continuity is not null)
            filter["continuity"] = Continuity;
        if (Realm is not null)
            // null matches a missing field too: a node with no realm recorded is Unknown (see RealmMatches).
            filter["realm"] = new BsonDocument("$in", new BsonArray { Realm, nameof(RealmKind.Unknown), BsonNull.Value, "" });
        return filter;
    }

    /// <summary>
    /// The <c>kg.edges</c> filter for the same scope. Edges written before realm was denormalised
    /// have no realm fields and are not hidden by it.
    /// </summary>
    public BsonDocument EdgeFilter()
    {
        var clauses = new BsonArray();
        if (Continuity is not null)
            clauses.Add(new BsonDocument("continuity", Continuity));
        if (Realm is not null)
        {
            var accepted = new BsonArray { Realm, nameof(RealmKind.Unknown) };
            foreach (var field in new[] { "fromRealm", "toRealm" })
            {
                clauses.Add(new BsonDocument("$or", new BsonArray { new BsonDocument(field, new BsonDocument("$exists", false)), new BsonDocument(field, new BsonDocument("$in", accepted)) }));
            }
        }
        return clauses.Count == 0 ? new BsonDocument() : new BsonDocument("$and", clauses);
    }
}

/// <summary>Pure pieces of the comparison, kept separate so they are unit-testable without Mongo.</summary>
public static class HolocronAdditionsMath
{
    public const string PercentageNote =
        "Percent = additional ÷ baseline, where the baseline is the count of the same thing in the base knowledge graph (before Holocron). It is an increase over the baseline, not a share of the combined total.";

    /// <summary>Additional ÷ baseline as a percentage; null when there is no baseline to divide by.</summary>
    public static double? Percent(long additional, long baseline) => baseline <= 0 ? null : Math.Round(additional * 100.0 / baseline, 2);

    /// <summary>
    /// The reverse label of <paramref name="label"/> as the graph itself declares it (the label registry
    /// that also drives <c>kg.edges.reverseLabel</c> and every relationship read), or null when it has none.
    /// </summary>
    public static string? ReverseOf(string label) => KnowledgeGraphQueryService.TryGetReverse(label, out var reverse) && !string.IsNullOrEmpty(reverse) ? reverse : null;
}

/// <summary>
/// Read-only comparison of what the Holocron's article-derived enrichments add on top of the
/// infobox-derived base graph: edges that do not exist in <c>kg.edges</c> and properties a node's
/// infobox never had. Everything is deduplicated by target (several enrichment rows for the same
/// edge or attribute count once) and re-checked against the current base graph, so an edge or
/// attribute the base later gained is no longer counted as an addition. One <see cref="HolocronAdditionsScope"/>
/// governs every figure.
/// <para>
/// A relationship is judged with the graph's own reversal rules (<see cref="RelationshipDedup.Tracker"/>):
/// <c>A -[master_of]-&gt; B</c> and <c>B -[apprentice_of]-&gt; A</c> are one fact, a symmetric label such as
/// <c>sibling_of</c> reads the same from both ends (so two reciprocal rows count once), and a directed label
/// flipped (<c>parent_of</c> A→B versus B→A) is a different relationship and is kept.
/// </para>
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

    sealed record NodeInfo(string? Continuity, string? Realm, HashSet<string>? Keys);

    public HolocronAdditionsService(IMongoClient mongoClient, IOptions<SettingsOptions> settings, IMemoryCache cache)
    {
        var db = mongoClient.GetDatabase(settings.Value.DatabaseName);
        _nodeEnrichments = db.GetCollection<BsonDocument>(Collections.KgEnrichments);
        _edgeEnrichments = db.GetCollection<BsonDocument>(Collections.KgEdgeEnrichments);
        _nodes = db.GetCollection<BsonDocument>(Collections.KgNodes);
        _edges = db.GetCollection<BsonDocument>(Collections.KgEdges);
        _cache = cache;
    }

    /// <summary>Normalises the site continuity filter: only Canon/Legends narrow the comparison; anything else means both.</summary>
    public static string? NormalizeContinuity(string? continuity) => HolocronAdditionsScope.NormalizeContinuity(continuity);

    /// <summary>Normalises the site realm filter: only Star Wars/Real narrow the comparison; anything else means both.</summary>
    public static string? NormalizeRealm(string? realm) => HolocronAdditionsScope.NormalizeRealm(realm);

    public Task<HolocronAdditionsSummary> GetAsync(string? continuity, string? realm, CancellationToken ct)
    {
        var scope = HolocronAdditionsScope.Create(continuity, realm);
        return _cache.GetOrCreateAsync(scope.CacheKey, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            return ComputeAsync(scope, ct);
        })!;
    }

    async Task<HolocronAdditionsSummary> ComputeAsync(HolocronAdditionsScope scope, CancellationToken ct)
    {
        var edgesTask = ComputeEdgesAsync(scope, ct);
        var attributesTask = ComputeAttributesAsync(scope, ct);
        await Task.WhenAll(edgesTask, attributesTask);
        var (edges, annotated, filled, edgeLatest) = edgesTask.Result;
        var (attributes, augmented, nodeLatest) = attributesTask.Result;

        var latest = new[] { edgeLatest, nodeLatest }.Max();
        return new HolocronAdditionsSummary(
            scope.Continuity,
            scope.Realm,
            DateTime.UtcNow,
            latest,
            edges,
            attributes,
            new HolocronRefinementCounts(augmented, annotated, filled),
            HolocronAdditionsMath.PercentageNote
        );
    }

    // ── Shared helpers ───────────────────────────────────────────────────

    static DateTime? ReadLatest(BsonDocument d) => d.TryGetValue("latest", out var l) && l.IsValidDateTime ? l.ToUniversalTime() : null;

    /// <summary>The names of properties that actually hold a value — never the values themselves.</summary>
    static BsonDocument NonEmptyPropertyKeys() =>
        new(
            "$map",
            new BsonDocument
            {
                ["input"] = new BsonDocument(
                    "$filter",
                    new BsonDocument
                    {
                        ["input"] = new BsonDocument("$objectToArray", new BsonDocument("$ifNull", new BsonArray { "$properties", new BsonDocument() })),
                        ["cond"] = new BsonDocument("$gt", new BsonArray { ValueSize("$$this.v"), 0 }),
                    }
                ),
                ["in"] = "$$this.k",
            }
        );

    /// <summary>Size of a property's value list; a property holding a non-list (or nothing) has no values.</summary>
    static BsonDocument ValueSize(string path) => new("$cond", new BsonArray { new BsonDocument("$isArray", path), new BsonDocument("$size", path), 0 });

    async Task<Dictionary<int, NodeInfo>> LoadNodesAsync(IEnumerable<int> ids, bool withKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, NodeInfo>();
        foreach (var batch in ids.Distinct().Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var projection = new BsonDocument { ["continuity"] = 1, ["realm"] = 1 };
            if (withKeys)
                projection["keys"] = NonEmptyPropertyKeys();
            var docs = await _nodes.Aggregate().Match(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(batch)))).Project(projection).ToListAsync(ct);
            foreach (var n in docs)
            {
                result[n["_id"].ToInt32()] = new NodeInfo(
                    n.TryGetValue("continuity", out var c) && c.IsString ? c.AsString : null,
                    n.TryGetValue("realm", out var r) && r.IsString ? r.AsString : null,
                    withKeys ? n["keys"].AsBsonArray.Select(k => k.AsString).ToHashSet(StringComparer.Ordinal) : null
                );
            }
        }
        return result;
    }

    // ── Edges ────────────────────────────────────────────────────────────

    async Task<(HolocronAdditionMetric Edges, int Annotated, int FillGap, DateTime? Latest)> ComputeEdgesAsync(HolocronAdditionsScope scope, CancellationToken ct)
    {
        // One row per distinct (operation, edge), however many Active enrichment rows describe it.
        var raw = await _edgeEnrichments
            .Aggregate()
            .Match(new BsonDocument("status", "Active"))
            .Group(
                new BsonDocument
                {
                    ["_id"] = new BsonDocument
                    {
                        ["o"] = "$operation",
                        ["f"] = "$fromId",
                        ["t"] = "$toId",
                        ["l"] = "$label",
                    },
                    ["rows"] = new BsonDocument("$sum", 1),
                    ["latest"] = new BsonDocument("$max", "$createdAt"),
                }
            )
            .ToListAsync(ct);
        var groups = raw.Where(d => d["_id"]["l"].IsString)
            .Select(d => (Op: d["_id"]["o"].AsString, From: d["_id"]["f"].ToInt32(), To: d["_id"]["t"].ToInt32(), Label: d["_id"]["l"].AsString, Rows: d["rows"].ToInt32(), Latest: ReadLatest(d)))
            .ToList();

        // Scope: the source node matches continuity + realm, the target matches realm; both must exist.
        var nodes = await LoadNodesAsync(groups.SelectMany(g => new[] { g.From, g.To }), withKeys: false, ct);
        var inScope = groups.Where(g => nodes.TryGetValue(g.From, out var f) && scope.NodeInScope(f.Continuity, f.Realm) && nodes.TryGetValue(g.To, out var t) && scope.RealmMatches(t.Realm)).ToList();

        var adds = inScope.Where(g => g.Op == "Add").ToList();
        var rowCount = adds.Sum(g => g.Rows);
        var annotated = inScope.Count(g => g.Op == "Annotate");
        var filled = inScope.Count(g => g.Op == "FillGap");
        var latest = inScope.Select(g => g.Latest).Max();

        // The base edges the additions are judged against: same scope, any spelling of the same fact.
        // One tracker for the whole run: the base edges first, then each candidate, so a candidate that
        // repeats a base edge, its reverse twin or an earlier (reciprocal) candidate is rejected.
        var ledger = new RelationshipDedup.Tracker();
        var additional = new List<(int From, int To, string Label)>();
        foreach (var batch in adds.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();

            var clauses = new BsonArray();
            foreach (var g in batch)
            {
                clauses.Add(
                    new BsonDocument
                    {
                        ["fromId"] = g.From,
                        ["toId"] = g.To,
                        ["label"] = g.Label,
                    }
                );
                // The same fact read from the other end: stored under the reverse label, or stored with this label as its reverse.
                if (HolocronAdditionsMath.ReverseOf(g.Label) is { } reverse)
                {
                    clauses.Add(
                        new BsonDocument
                        {
                            ["fromId"] = g.To,
                            ["toId"] = g.From,
                            ["label"] = reverse,
                        }
                    );
                }
                clauses.Add(
                    new BsonDocument
                    {
                        ["fromId"] = g.To,
                        ["toId"] = g.From,
                        ["reverseLabel"] = g.Label,
                    }
                );
            }

            var filter = new BsonDocument("$or", clauses);
            if (!scope.IsUnfiltered)
                filter = new BsonDocument("$and", new BsonArray { filter, scope.EdgeFilter() });
            var found = await _edges
                .Find(filter)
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
                ledger.TryAdd(e["fromId"].ToInt32(), e["toId"].ToInt32(), e["label"].AsString, e.TryGetValue("reverseLabel", out var r) && r.IsString ? r.AsString : null);

            foreach (var g in batch)
            {
                if (ledger.TryAdd(g.From, g.To, g.Label))
                    additional.Add((g.From, g.To, g.Label));
            }
        }

        var baseline = scope.IsUnfiltered ? await _edges.EstimatedDocumentCountAsync(cancellationToken: ct) : await _edges.CountDocumentsAsync(scope.EdgeFilter(), cancellationToken: ct);

        var top = additional
            .GroupBy(a => a.Label, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(TopN)
            .Select(g => new HolocronAdditionBreakdownRow(g.Key, g.Count()))
            .ToList();

        var metric = new HolocronAdditionMetric(
            additional.Count,
            rowCount,
            baseline,
            "edges in the base knowledge graph (kg.edges)" + ScopeSuffix(scope),
            HolocronAdditionsMath.Percent(additional.Count, baseline),
            top
        );
        return (metric, annotated, filled, latest);
    }

    // ── Attributes ───────────────────────────────────────────────────────

    async Task<(HolocronAdditionMetric Attributes, int Augmented, DateTime? Latest)> ComputeAttributesAsync(HolocronAdditionsScope scope, CancellationToken ct)
    {
        var raw = await _nodeEnrichments
            .Aggregate()
            .Match(new BsonDocument("status", "Active"))
            .Group(
                new BsonDocument
                {
                    ["_id"] = new BsonDocument
                    {
                        ["o"] = "$operation",
                        ["p"] = "$pageId",
                        ["f"] = "$fieldPath",
                    },
                    ["rows"] = new BsonDocument("$sum", 1),
                    ["latest"] = new BsonDocument("$max", "$createdAt"),
                }
            )
            .ToListAsync(ct);
        var groups = raw.Where(d => d["_id"]["f"].IsString)
            .Select(d => (Op: d["_id"]["o"].AsString, PageId: d["_id"]["p"].ToInt32(), Field: d["_id"]["f"].AsString, Rows: d["rows"].ToInt32(), Latest: ReadLatest(d)))
            .ToList();

        var nodes = await LoadNodesAsync(groups.Select(g => g.PageId), withKeys: true, ct);
        var inScope = groups.Where(g => nodes.TryGetValue(g.PageId, out var n) && scope.NodeInScope(n.Continuity, n.Realm)).ToList();

        var adds = inScope.Where(g => g.Op == "Add").ToList();
        var rowCount = adds.Sum(g => g.Rows);
        var augmented = inScope.Count(g => g.Op == "Augment");
        var latest = inScope.Select(g => g.Latest).Max();

        // An attribute is an addition only while the infobox still lacks it (an empty list is lacking).
        var additional = adds.Where(g => !nodes[g.PageId].Keys!.Contains(g.Field)).Select(g => (g.PageId, g.Field)).ToList();

        // Baseline: how many (node, property) pairs the base graph holds, counted the same way as above.
        var baselinePipeline = _nodes.Aggregate();
        if (!scope.IsUnfiltered)
            baselinePipeline = baselinePipeline.Match(scope.NodeFilter());
        var baselineDoc = await baselinePipeline
            .Group(new BsonDocument { ["_id"] = BsonNull.Value, ["n"] = new BsonDocument("$sum", new BsonDocument("$size", NonEmptyPropertyKeys())) })
            .FirstOrDefaultAsync(ct);
        var baseline = baselineDoc is null ? 0L : baselineDoc["n"].ToInt64();

        var top = additional
            .GroupBy(a => a.Field, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(TopN)
            .Select(g => new HolocronAdditionBreakdownRow(g.Key, g.Count()))
            .ToList();

        var metric = new HolocronAdditionMetric(
            additional.Count,
            rowCount,
            baseline,
            "infobox attributes in the base knowledge graph (kg.nodes properties holding a value, one per node and property name)" + ScopeSuffix(scope),
            HolocronAdditionsMath.Percent(additional.Count, baseline),
            top
        );
        return (metric, augmented, latest);
    }

    static string ScopeSuffix(HolocronAdditionsScope scope) =>
        (scope.Continuity, scope.Realm) switch
        {
            (null, null) => "",
            (var c, null) => $", {c} only",
            (null, var r) => $", {RealmLabel(r)} only",
            (var c, var r) => $", {c} and {RealmLabel(r)} only",
        };

    static string RealmLabel(string? realm) => realm == nameof(RealmKind.Starwars) ? "Star Wars" : "Real-world";
}
