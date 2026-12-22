using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.ApiService.Controllers;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

[TestClass]
[TestCategory(TestTiers.Integration)]
public class KnowledgeGraphEdgeCalendarTests
{
    const string DatabaseName = "test-kg-edge-calendar";
    const int Lucas = 70;
    const int Thx = 71;
    const int Sidious = 452582;
    const int Apprentice = 452583;
    const int LegacyPage = 72;
    static RelationshipGraphController _controller = null!;

    [ClassInitialize]
    public static async Task SeedAsync(TestContext context)
    {
        await MongoContainerFixture.EnsureInitializedAsync();
        var db = MongoContainerFixture.GetDatabase(DatabaseName);
        var ct = context.CancellationToken;
        var legacy = new GraphNode
        {
            PageId = LegacyPage,
            Name = "Legacy publication",
            Type = "Book",
        }.ToBsonDocument();
        legacy.Remove("realm");
        await db.GetCollection<BsonDocument>(Collections.KgNodes)
            .InsertManyAsync(
                [
                    new GraphNode
                    {
                        PageId = Lucas,
                        Name = "George Lucas",
                        Type = KgNodeTypes.Person,
                        Realm = Realm.Real,
                    }.ToBsonDocument(),
                    new GraphNode
                    {
                        PageId = Thx,
                        Name = "THX",
                        Type = KgNodeTypes.RealCompany,
                        Realm = Realm.Real,
                    }.ToBsonDocument(),
                    MongoContainerFixture.Node(Sidious, "Darth Sidious", KgNodeTypes.Character).ToBsonDocument(),
                    MongoContainerFixture.Node(Apprentice, "Apprentice", KgNodeTypes.Character).ToBsonDocument(),
                    legacy,
                ],
                cancellationToken: ct
            );
        await db.GetCollection<RelationshipEdge>(Collections.KgEdges)
            .InsertManyAsync(
                [
                    Edge(Lucas, Thx, "founded", null, null),
                    Edge(Thx, Lucas, "founded_by", 1944, null),
                    Edge(LegacyPage, Lucas, "authored_by", 1985, null),
                    Edge(Lucas, Sidious, "created", 1977, 4),
                    Edge(Sidious, Apprentice, "master_of", -19, 4),
                ],
                cancellationToken: ct
            );
        _controller = new RelationshipGraphController(new KnowledgeGraphQueryService(MongoContainerFixture.Client, Options.Create(new SettingsOptions { DatabaseName = DatabaseName })));
    }

    [TestMethod]
    [DataRow(Lucas, Thx, Calendar.Real, 1944, null)]
    [DataRow(Thx, Lucas, Calendar.Real, 1944, null)]
    [DataRow(LegacyPage, Lucas, Calendar.Real, 1985, null)]
    [DataRow(Lucas, Sidious, Calendar.Unknown, 1977, 4)]
    [DataRow(Sidious, Apprentice, Calendar.Galactic, -19, 4)]
    public async Task EdgeYears_UseTheEndpointCalendar(int id, int otherId, Calendar calendar, int fromYear, int? toYear)
    {
        var result = await _controller.GetEdges(id);
        var edge = result.Edges.Single(e => e.OtherId == otherId);

        Assert.AreEqual(calendar, edge.YearCalendar);
        Assert.AreEqual(fromYear, edge.FromYear);
        Assert.AreEqual(toYear, edge.ToYear);
    }

    static RelationshipEdge Edge(int fromId, int toId, string label, int? fromYear, int? toYear) =>
        new()
        {
            Id = ObjectId.GenerateNewId().ToString(),
            FromId = fromId,
            ToId = toId,
            Label = label,
            FromYear = fromYear,
            ToYear = toYear,
        };
}
