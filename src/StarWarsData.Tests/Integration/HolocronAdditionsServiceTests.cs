using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services.AI.Agents.Holocron;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

/// <summary>
/// Issue #84: additions are deduplicated per distinct edge / attribute, re-checked against the
/// current base graph, restricted to Active enrichments, and reported with an explicit baseline.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Integration)]
[DoNotParallelize]
public sealed class HolocronAdditionsServiceTests
{
    [ClassInitialize]
    public static async Task ClassSetup(TestContext _) => await MongoContainerFixture.EnsureInitializedAsync();

    static (HolocronAdditionsService Service, IMongoDatabase Db) Create()
    {
        var name = $"holocron-additions-{Guid.NewGuid():N}";
        var db = MongoContainerFixture.Client.GetDatabase(name);
        var service = new HolocronAdditionsService(MongoContainerFixture.Client, Options.Create(new SettingsOptions { DatabaseName = name }), new MemoryCache(new MemoryCacheOptions()));
        return (service, db);
    }

    static BsonDocument Node(int id, string continuity, BsonDocument? props = null) =>
        new()
        {
            ["_id"] = id,
            ["continuity"] = continuity,
            ["properties"] = props ?? new BsonDocument(),
        };

    static BsonDocument EdgeEnr(int from, int to, string label, string op = "Add", string status = "Active") =>
        new()
        {
            ["fromId"] = from,
            ["toId"] = to,
            ["label"] = label,
            ["operation"] = op,
            ["status"] = status,
            ["createdAt"] = DateTime.UtcNow,
        };

    static BsonDocument NodeEnr(int pageId, string field, string op = "Add", string status = "Active") =>
        new()
        {
            ["pageId"] = pageId,
            ["fieldPath"] = field,
            ["operation"] = op,
            ["status"] = status,
            ["createdAt"] = DateTime.UtcNow,
        };

    static async Task SeedAsync(IMongoDatabase db)
    {
        await db.GetCollection<BsonDocument>(Collections.KgNodes)
            .InsertManyAsync([Node(1, "Canon", new BsonDocument("Affiliation", new BsonArray { "Jedi Order" })), Node(2, "Canon"), Node(3, "Legends")]);
        await db.GetCollection<BsonDocument>(Collections.KgEdges)
            .InsertOneAsync(
                new BsonDocument
                {
                    ["fromId"] = 1,
                    ["toId"] = 2,
                    ["label"] = "mentor_of",
                    ["reverseLabel"] = "apprentice_of",
                    ["continuity"] = "Canon",
                }
            );

        await db.GetCollection<BsonDocument>(Collections.KgEdgeEnrichments)
            .InsertManyAsync([
                EdgeEnr(1, 2, "mentor_of"), // already a base edge
                EdgeEnr(2, 1, "apprentice_of"), // the same base edge read from the other end
                EdgeEnr(1, 2, "rival_of"), // genuinely new ...
                EdgeEnr(1, 2, "rival_of"), // ... and duplicated: counts once
                EdgeEnr(1, 2, "foe_of", status: "Stale"), // no longer holds
                EdgeEnr(3, 1, "allied_with"), // new, Legends source
                EdgeEnr(99, 1, "ghost"), // source node does not exist
                EdgeEnr(1, 2, "mentor_of", op: "Annotate"), // refinement, not an addition
            ]);
        await db.GetCollection<BsonDocument>(Collections.KgEnrichments)
            .InsertManyAsync([
                NodeEnr(1, "Species"), // missing from the infobox
                NodeEnr(1, "Affiliation"), // the infobox has it
                NodeEnr(2, "Rank"),
                NodeEnr(2, "Rank"), // duplicate
                NodeEnr(3, "Era"), // Legends
                NodeEnr(1, "Homeworld", status: "Stale"),
                NodeEnr(1, "Affiliation", op: "Augment"),
            ]);
    }

    [TestMethod]
    public async Task BothContinuities_DedupesAndComparesAgainstBase()
    {
        var (service, db) = Create();
        await SeedAsync(db);

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(2, s.Edges.Additional, "rival_of once + allied_with");
        Assert.AreEqual(5, s.Edges.EnrichmentRows, "Active Add rows whose endpoints exist, before dedupe (the ghost source is out of scope)");
        Assert.AreEqual(1, s.Edges.Baseline);
        Assert.AreEqual(200.0, s.Edges.Percent);
        Assert.AreEqual(3, s.Attributes.Additional, "Species, Rank, Era");
        Assert.AreEqual(5, s.Attributes.EnrichmentRows);
        Assert.AreEqual(1, s.Attributes.Baseline, "node 1 holds one infobox property");
        Assert.AreEqual(300.0, s.Attributes.Percent);
        Assert.AreEqual(1, s.Refinements.AnnotatedEdges);
        Assert.AreEqual(1, s.Refinements.ExtraValuesOnExistingAttributes);
        Assert.IsNotNull(s.LatestEnrichmentAt);
    }

    [TestMethod]
    public async Task CanonOnly_ExcludesLegendsSources()
    {
        var (service, db) = Create();
        await SeedAsync(db);

        var s = await service.GetAsync("Canon", null, CancellationToken.None);

        Assert.AreEqual(1, s.Edges.Additional);
        Assert.AreEqual(2, s.Attributes.Additional);
        Assert.AreEqual("Canon", s.Continuity);
    }

    [TestMethod]
    public async Task EmptyGraph_HasZeroCountsAndNoPercentage()
    {
        var (service, _) = Create();

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(0, s.Edges.Additional);
        Assert.AreEqual(0, s.Edges.EnrichmentRows);
        Assert.IsNull(s.Edges.Percent);
        Assert.IsNull(s.Attributes.Percent);
        Assert.IsNull(s.LatestEnrichmentAt);
    }

    [TestMethod]
    public async Task AttributeAddedToBaseLater_NoLongerCounts()
    {
        var (service, db) = Create();
        await SeedAsync(db);
        await db.GetCollection<BsonDocument>(Collections.KgNodes)
            .UpdateOneAsync(new BsonDocument("_id", 1), new BsonDocument("$set", new BsonDocument("properties.Species", new BsonArray { "Human" })));

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(2, s.Attributes.Additional, "Species now exists in the infobox data");
    }

    // ── Site-filter scope (continuity + realm) applies to every figure ──────────────────────────

    static BsonDocument ScopedNode(int id, string continuity, string? realm, BsonDocument? props = null)
    {
        var n = Node(id, continuity, props);
        if (realm is not null)
            n["realm"] = realm;
        return n;
    }

    static BsonDocument BaseEdge(int from, int to, string label, string? reverse, string continuity, string fromRealm, string toRealm)
    {
        var e = new BsonDocument
        {
            ["fromId"] = from,
            ["toId"] = to,
            ["label"] = label,
            ["continuity"] = continuity,
            ["fromRealm"] = fromRealm,
            ["toRealm"] = toRealm,
        };
        if (reverse is not null)
            e["reverseLabel"] = reverse;
        return e;
    }

    static async Task SeedScopedAsync(IMongoDatabase db)
    {
        await db.GetCollection<BsonDocument>(Collections.KgNodes)
            .InsertManyAsync([
                ScopedNode(
                    1,
                    "Canon",
                    "Starwars",
                    new BsonDocument
                    {
                        ["Affiliation"] = new BsonArray { "Jedi Order" },
                        ["Empty"] = new BsonArray(),
                    }
                ),
                ScopedNode(2, "Canon", "Starwars"),
                ScopedNode(3, "Legends", "Starwars", new BsonDocument("Era", new BsonArray { "Old Republic" })),
                ScopedNode(4, "Canon", "Real", new BsonDocument("Occupation", new BsonArray { "Actor" })),
                ScopedNode(5, "Canon", null, new BsonDocument("Rank", new BsonArray { "Captain" })), // realm never recorded: Unknown, which no realm filter hides
            ]);
        await db.GetCollection<BsonDocument>(Collections.KgEdges)
            .InsertManyAsync([
                BaseEdge(1, 2, "mentor_of", "apprentice_of", "Canon", "Starwars", "Starwars"),
                BaseEdge(3, 1, "allied_with", null, "Legends", "Starwars", "Starwars"),
                BaseEdge(4, 1, "portrayed", null, "Canon", "Real", "Starwars"),
            ]);
        await db.GetCollection<BsonDocument>(Collections.KgEdgeEnrichments)
            .InsertManyAsync([
                EdgeEnr(1, 2, "rival_of"), // Canon, Star Wars
                EdgeEnr(3, 1, "ally_of_ally"), // Legends source
                EdgeEnr(1, 4, "met"), // Star Wars source, Real target
                EdgeEnr(4, 1, "author_of"), // Real source
                EdgeEnr(5, 2, "knew"), // Unknown realm source: kept by a realm filter
                EdgeEnr(1, 2, "mentor_of", op: "Annotate"),
                EdgeEnr(3, 1, "allied_with", op: "Annotate"), // Legends refinement
                EdgeEnr(4, 1, "portrayed", op: "FillGap"), // Real refinement
            ]);
        await db.GetCollection<BsonDocument>(Collections.KgEnrichments)
            .InsertManyAsync([
                NodeEnr(1, "Species"),
                NodeEnr(3, "Home"), // Legends
                NodeEnr(4, "Birthplace"), // Real
                NodeEnr(1, "Affiliation", op: "Augment"),
                NodeEnr(3, "Era", op: "Augment"), // Legends refinement
                NodeEnr(4, "Occupation", op: "Augment"), // Real refinement
            ]);
    }

    [TestMethod]
    public async Task CanonAndStarWars_ExcludesRealOnlyAdditionsAndLegendsRefinements()
    {
        var (service, db) = Create();
        await SeedScopedAsync(db);

        var s = await service.GetAsync("Canon", "Starwars", CancellationToken.None);

        Assert.AreEqual("Canon", s.Continuity);
        Assert.AreEqual("Starwars", s.Realm);
        Assert.AreEqual(2, s.Edges.Additional, "rival_of and the Unknown-realm source; not the Legends, Real-target or Real-source rows");
        Assert.AreEqual(2, s.Edges.EnrichmentRows, "rows are scoped the same way as additions");
        Assert.AreEqual(1, s.Edges.Baseline, "only the Canon, Star Wars base edge");
        Assert.AreEqual(200.0, s.Edges.Percent);
        Assert.AreEqual(1, s.Attributes.Additional, "Species; not the Legends or Real node");
        Assert.AreEqual(1, s.Attributes.EnrichmentRows);
        Assert.AreEqual(2, s.Attributes.Baseline, "Affiliation plus the realm-less (Unknown) node Rank: the empty list and the Legends/Real nodes are not in scope");
        Assert.AreEqual(1, s.Refinements.ExtraValuesOnExistingAttributes, "only the Canon augment");
        Assert.AreEqual(1, s.Refinements.AnnotatedEdges, "only the Canon annotation");
        Assert.AreEqual(0, s.Refinements.EdgeYearsFilled, "the only gap fill is on a Real edge");
    }

    [TestMethod]
    public async Task RealOnly_KeepsRealNodesAndHidesStarWarsOnes()
    {
        var (service, db) = Create();
        await SeedScopedAsync(db);

        var s = await service.GetAsync(null, "Real", CancellationToken.None);

        Assert.AreEqual(0, s.Edges.Additional, "every edge enrichment touches a Star Wars endpoint except Unknown→Star Wars ones");
        Assert.AreEqual(1, s.Attributes.Additional, "Birthplace on the Real node");
        Assert.AreEqual(1, s.Refinements.ExtraValuesOnExistingAttributes, "the Real augment only");
        Assert.AreEqual(0, s.Refinements.AnnotatedEdges);
        Assert.AreEqual(0, s.Refinements.EdgeYearsFilled, "its target is a Star Wars node");
        Assert.AreEqual(0, s.Edges.Baseline, "no base edge has two Real/Unknown ends");
        Assert.IsNull(s.Edges.Percent);
    }

    [TestMethod]
    public async Task LatestEnrichment_FollowsTheSameScope()
    {
        var (service, db) = Create();
        await SeedScopedAsync(db);
        var future = DateTime.UtcNow.AddDays(30);
        await db.GetCollection<BsonDocument>(Collections.KgEnrichments)
            .UpdateOneAsync(new BsonDocument { ["pageId"] = 4, ["fieldPath"] = "Birthplace" }, new BsonDocument("$set", new BsonDocument("createdAt", future)));

        var canon = await service.GetAsync("Canon", "Starwars", CancellationToken.None);
        var real = await service.GetAsync(null, "Real", CancellationToken.None);

        Assert.IsTrue(canon.LatestEnrichmentAt < future.AddDays(-1), "a Real-only enrichment must not set the Star Wars page's latest timestamp");
        Assert.IsTrue(real.LatestEnrichmentAt >= future.AddSeconds(-1));
    }

    [TestMethod]
    public async Task EachScopeIsCachedSeparately()
    {
        var (service, db) = Create();
        await SeedScopedAsync(db);

        var starWars = await service.GetAsync("Canon", "Starwars", CancellationToken.None);
        var real = await service.GetAsync("Canon", "Real", CancellationToken.None);
        var again = await service.GetAsync("Canon", "Starwars", CancellationToken.None);

        Assert.AreNotEqual(starWars.Attributes.Additional + starWars.Edges.Additional, real.Attributes.Additional + real.Edges.Additional);
        Assert.AreSame(starWars, again, "the same scope is served from the cache");
        Assert.AreEqual("Real", real.Realm);
    }

    [TestMethod]
    public async Task EmptyAttributeLists_AreMissingAndNotBaseline()
    {
        var (service, db) = Create();
        await db.GetCollection<BsonDocument>(Collections.KgNodes)
            .InsertOneAsync(
                Node(
                    1,
                    "Canon",
                    new BsonDocument
                    {
                        ["Species"] = new BsonArray(),
                        ["Rank"] = new BsonArray { "Master" },
                    }
                )
            );
        await db.GetCollection<BsonDocument>(Collections.KgEnrichments).InsertManyAsync([NodeEnr(1, "Species"), NodeEnr(1, "Rank")]);

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(1, s.Attributes.Additional, "Species is empty in the infobox, Rank is held");
        Assert.AreEqual(1, s.Attributes.Baseline, "only Rank holds a value");
    }

    // ── Relationship reversal semantics ──────────────────────────────────────────────────────

    static async Task SeedRelationshipAsync(IMongoDatabase db, IEnumerable<BsonDocument> baseEdges, params BsonDocument[] enrichments)
    {
        await db.GetCollection<BsonDocument>(Collections.KgNodes).InsertManyAsync([Node(1, "Canon"), Node(2, "Canon"), Node(3, "Canon")]);
        var edges = baseEdges.ToList();
        if (edges.Count > 0)
            await db.GetCollection<BsonDocument>(Collections.KgEdges).InsertManyAsync(edges);
        await db.GetCollection<BsonDocument>(Collections.KgEdgeEnrichments).InsertManyAsync(enrichments);
    }

    static BsonDocument PlainEdge(int from, int to, string label, string? reverse) => BaseEdge(from, to, label, reverse, "Canon", "Starwars", "Starwars");

    [TestMethod]
    public async Task ReciprocalSymmetricEnrichments_CountOnce()
    {
        var (service, db) = Create();
        await SeedRelationshipAsync(db, [], EdgeEnr(1, 2, "sibling_of"), EdgeEnr(2, 1, "sibling_of"));

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(1, s.Edges.Additional, "A sibling_of B and B sibling_of A are one fact");
        Assert.AreEqual(2, s.Edges.EnrichmentRows);
    }

    [TestMethod]
    public async Task SymmetricBaseEdge_MakesTheOtherDirectionRedundant()
    {
        var (service, db) = Create();
        await SeedRelationshipAsync(db, [PlainEdge(1, 2, "sibling_of", "sibling_of")], EdgeEnr(2, 1, "sibling_of"));

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(0, s.Edges.Additional);
    }

    [TestMethod]
    public async Task OppositeDirectedRelationship_IsKept_ButItsReverseSpellingIsNot()
    {
        var (service, db) = Create();
        await SeedRelationshipAsync(
            db,
            [PlainEdge(1, 2, "parent_of", "child_of")],
            EdgeEnr(2, 1, "child_of"), // the same fact read from the child's end
            EdgeEnr(2, 1, "parent_of"), // the opposite relationship: a genuinely different claim
            EdgeEnr(1, 3, "parent_of")
        );

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(2, s.Edges.Additional, "2 parent_of 1 and 1 parent_of 3");
        CollectionAssert.AreEquivalent(new[] { "parent_of" }, s.Edges.Top.Select(r => r.Name).ToArray());
        Assert.AreEqual(2, s.Edges.Top.Single().Count);
    }

    [TestMethod]
    public async Task ReverseSpellingOfABaseEdge_IsRedundantEvenForLabelsTheRegistryDoesNotKnow()
    {
        var (service, db) = Create();
        await SeedRelationshipAsync(db, [PlainEdge(1, 2, "custom_forward", "custom_reverse")], EdgeEnr(2, 1, "custom_reverse"), EdgeEnr(1, 2, "custom_forward"));

        var s = await service.GetAsync(null, null, CancellationToken.None);

        Assert.AreEqual(0, s.Edges.Additional, "the base edge's own reverseLabel identifies its mirror");
    }
}
