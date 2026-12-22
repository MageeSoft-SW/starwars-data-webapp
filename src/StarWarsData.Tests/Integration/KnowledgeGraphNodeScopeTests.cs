using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.ApiService.Controllers;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

[TestClass]
[TestCategory(TestTiers.Integration)]
public class KnowledgeGraphNodeScopeTests
{
    const string DatabaseName = "test-kg-node-scope";
    static RelationshipGraphController _controller = null!;

    [ClassInitialize]
    public static async Task SeedAsync(TestContext context)
    {
        await MongoContainerFixture.EnsureInitializedAsync();
        var database = MongoContainerFixture.GetDatabase(DatabaseName);
        var ct = context.CancellationToken;
        GraphNode[] nodes =
        [
            new()
            {
                PageId = 70,
                Name = "George Lucas",
                Type = KgNodeTypes.Person,
                Realm = Realm.Real,
            },
            new()
            {
                PageId = 8938,
                Name = "Industrial Light & Magic",
                Type = KgNodeTypes.RealCompany,
                Realm = Realm.Real,
            },
            new()
            {
                PageId = 3546,
                Name = "Star Wars Insider",
                Type = "MagazineSeries",
                Realm = Realm.Real,
            },
            new()
            {
                PageId = 10,
                Name = "Canon relative",
                Type = KgNodeTypes.Character,
                Realm = Realm.Starwars,
                Continuity = Continuity.Canon,
            },
            new()
            {
                PageId = 11,
                Name = "Legends planet",
                Type = KgNodeTypes.CelestialBody,
                Realm = Realm.Starwars,
                Continuity = Continuity.Legends,
            },
            new()
            {
                PageId = 12,
                Name = "Shared family",
                Type = KgNodeTypes.Family,
                Realm = Realm.Starwars,
                Continuity = Continuity.Both,
            },
            new()
            {
                PageId = 13,
                Name = "Unclassified site",
                Type = KgNodeTypes.Location,
                Realm = Realm.Starwars,
            },
            new()
            {
                PageId = 14,
                Name = "Legacy monument",
                Type = KgNodeTypes.Structure,
                Realm = Realm.Starwars,
            },
            new()
            {
                PageId = 15,
                Name = "Legends publication",
                Type = "MagazineSeries",
                Realm = Realm.Real,
                Continuity = Continuity.Legends,
            },
        ];
        var documents = nodes.Select(node => node.ToBsonDocument()).ToList();
        documents.Single(doc => doc["_id"].AsInt32 == 14).Remove("continuity");
        await database.GetCollection<BsonDocument>(Collections.KgNodes).InsertManyAsync(documents, cancellationToken: ct);
        await database
            .GetCollection<RelationshipEdge>(Collections.KgEdges)
            .InsertManyAsync(
                [
                    new()
                    {
                        FromId = 10,
                        ToId = 12,
                        Label = "family",
                        Continuity = Continuity.Canon,
                    },
                    new()
                    {
                        FromId = 12,
                        ToId = 10,
                        Label = "has_member",
                        Continuity = Continuity.Canon,
                    },
                ],
                cancellationToken: ct
            );
        await database.CreateViewAsync(Collections.KgNodesEnriched, Collections.KgNodes, new EmptyPipelineDefinition<GraphNode>(), cancellationToken: ct);
        _controller = new RelationshipGraphController(new KnowledgeGraphQueryService(MongoContainerFixture.Client, Options.Create(new SettingsOptions { DatabaseName = DatabaseName })));
    }

    [TestMethod]
    [DataRow("Canon", null, new[] { 70, 8938, 3546, 10, 12, 13, 14 })]
    [DataRow("Legends", null, new[] { 70, 8938, 3546, 11, 12, 13, 14, 15 })]
    [DataRow("Both", null, new[] { 70, 8938, 3546, 10, 11, 12, 13, 14, 15 })]
    [DataRow("Canon", "Starwars", new[] { 10, 12, 13, 14 })]
    [DataRow("Canon", "Real", new[] { 70, 8938, 3546 })]
    [DataRow("Legends", "Real", new[] { 70, 8938, 3546, 15 })]
    public async Task NodeDiscovery_OnlyExcludesTheOtherContinuityAndRespectsRealm(string continuity, string? realm, int[] ids)
    {
        var temporal = await _controller.BrowseTemporalNodes(continuity: continuity, realm: realm);
        var browse = await _controller.Browse(continuity: continuity, realm: realm);

        CollectionAssert.AreEquivalent(ids, temporal.Items.Select(node => node.Id).ToArray());
        CollectionAssert.AreEquivalent(ids, browse.Items.Select(node => node.Id).ToArray());
        Assert.AreEqual((long)ids.Length, temporal.Total);
        Assert.AreEqual((long)ids.Length, browse.Total);
    }

    [TestMethod]
    public async Task NameSearch_FindsGeorgeLucasWithCanonAndRealWorldEnabled()
    {
        var result = await _controller.Search("George Lucas", continuity: "Canon", realm: "Real");

        Assert.HasCount(1, result);
        Assert.AreEqual(70, result[0].Id);
        Assert.AreEqual(nameof(Continuity.Unknown), result[0].Continuity);
    }

    [TestMethod]
    public async Task FamilySearch_FindsSharedFamilyInEitherContinuityAndFiltersMemberMatches()
    {
        var canon = await _controller.SearchFamilies("Shared family", continuity: "Canon");
        var legends = await _controller.SearchFamilies("Shared family", continuity: "Legends");
        var canonByMember = await _controller.SearchFamilies("Canon relative", continuity: "Canon");
        var legendsByMember = await _controller.SearchFamilies("Canon relative", continuity: "Legends");

        Assert.AreEqual(12, canon.Single().Id);
        Assert.AreEqual(12, legends.Single().Id);
        Assert.AreEqual(12, canonByMember.Single().Id);
        Assert.IsEmpty(legendsByMember);
    }

    [TestMethod]
    public async Task Labels_IncludeMatchingEdgesForSharedNode()
    {
        var result = await _controller.GetLabels(12, continuity: "Canon");

        CollectionAssert.Contains(result.Labels, "has_member");
    }
}
