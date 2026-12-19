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

        var s = await service.GetAsync(null, CancellationToken.None);

        Assert.AreEqual(2, s.Edges.Additional, "rival_of once + allied_with");
        Assert.AreEqual(6, s.Edges.EnrichmentRows, "all Active Add rows, before dedupe");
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

        var s = await service.GetAsync("Canon", CancellationToken.None);

        Assert.AreEqual(1, s.Edges.Additional);
        Assert.AreEqual(2, s.Attributes.Additional);
        Assert.AreEqual("Canon", s.Continuity);
    }

    [TestMethod]
    public async Task EmptyGraph_HasZeroCountsAndNoPercentage()
    {
        var (service, _) = Create();

        var s = await service.GetAsync(null, CancellationToken.None);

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

        var s = await service.GetAsync(null, CancellationToken.None);

        Assert.AreEqual(2, s.Attributes.Additional, "Species now exists in the infobox data");
    }
}
