using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Mcp;
using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

/// <summary>
/// Spec 049 end to end against a real MongoDB: the production McpServer pipeline (key lookup in
/// <c>admin.mcp_clients</c>, the agents' real tool functions over <c>kg.*</c>, the audit sink) driven by
/// the official MCP C# client. Only Cloudflare Access is faked.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Integration)]
[DoNotParallelize]
public class McpServerToolsIntegrationTests
{
    const string Db = "test-starwars-mcp";
    static IMongoClient _client = null!;

    [ClassInitialize]
    public static async Task ClassSetup(TestContext _)
    {
        await MongoContainerFixture.EnsureInitializedAsync();
        _client = MongoContainerFixture.Client;
        var db = MongoContainerFixture.GetDatabase(Db);
        foreach (var name in new[] { Collections.KgNodes, Collections.KgEdges, Collections.KgNodesEnriched, Collections.KgEdgesEnriched, Collections.McpClients, Collections.McpAudit })
            await db.DropCollectionAsync(name);

        // Production reads both the base collections and the enriched views; seed both shapes the same.
        foreach (var nodes in new[] { Collections.KgNodes, Collections.KgNodesEnriched })
            await db.GetCollection<GraphNode>(nodes)
                .InsertManyAsync([
                    MongoContainerFixture.Node(100, "Dooku", KgNodeTypes.Character, "https://starwars.fandom.com/wiki/Dooku"),
                    MongoContainerFixture.Node(101, "Yoda", KgNodeTypes.Character, "https://starwars.fandom.com/wiki/Yoda"),
                    MongoContainerFixture.Node(102, "Qui-Gon Jinn", KgNodeTypes.Character),
                ]);
        foreach (var edges in new[] { Collections.KgEdges, Collections.KgEdgesEnriched })
            await db.GetCollection<RelationshipEdge>(edges).InsertManyAsync([Edge(100, 101, "apprentice_of", KgNodeTypes.Character), Edge(102, 100, "apprentice_of", KgNodeTypes.Character)]);
    }

    [TestMethod]
    public async Task Real_tools_answer_over_MCP_and_the_call_is_audited_without_values()
    {
        await using var host = await McpTestHost.StartAsync(mongo: _client, database: Db);
        await using var client = await host.ConnectAsync(await host.AddClientAsync("openclaw-it"));

        var tools = await client.ListToolsAsync();
        Assert.HasCount(11, tools);

        var details = await client.CallToolAsync(ToolNames.GraphRAG.GetEntityDetails, new Dictionary<string, object?> { ["entityIds"] = new[] { 100 } });
        Assert.IsFalse(details.IsError ?? false, Text(details));
        StringAssert.Contains(Json(details), "Dooku");

        var relationships = await client.CallToolAsync(ToolNames.GraphRAG.GetRelationships, new Dictionary<string, object?> { ["entityId"] = 100 });
        Assert.IsFalse(relationships.IsError ?? false, Text(relationships));
        StringAssert.Contains(Json(relationships), "Yoda");

        var search = await client.CallToolAsync(ToolNames.GraphRAG.SearchEntities, new Dictionary<string, object?> { ["names"] = new[] { "Dooku" } });
        Assert.IsFalse(search.IsError ?? false, Text(search));
        StringAssert.Contains(Json(search), "100");

        var audit = MongoContainerFixture.GetDatabase(Db).GetCollection<McpAuditRecord>(Collections.McpAudit);
        List<McpAuditRecord> rows = [];
        for (var i = 0; i < 100 && rows.Count(r => r.Method == "tools/call") < 3; i++)
        {
            await Task.Delay(50);
            rows = await audit.Find(r => r.ClientId == "openclaw-it").ToListAsync();
        }
        var calls = rows.Where(r => r.Method == "tools/call").ToList();
        Assert.HasCount(3, calls);
        Assert.IsTrue(calls.All(c => c.Outcome == "ok"), string.Join(", ", calls.Select(c => $"{c.Tool}:{c.Outcome}")));
        Assert.IsTrue(calls.All(c => c.ExpiresAt > c.At), "every row carries its TTL anchor");
        var raw = await MongoContainerFixture.GetDatabase(Db).GetCollection<BsonDocument>(Collections.McpAudit).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.DoesNotContain("Dooku", raw.ToJson(), "argument values must never reach the audit log");
    }

    [TestMethod]
    public async Task Revoked_client_in_the_database_is_refused()
    {
        await using var host = await McpTestHost.StartAsync(mongo: _client, database: Db);
        var key = await host.AddClientAsync("revoked-it");
        await MongoContainerFixture
            .GetDatabase(Db)
            .GetCollection<McpClientRecord>(Collections.McpClients)
            .UpdateOneAsync(c => c.Id == "revoked-it", Builders<McpClientRecord>.Update.Set(c => c.RevokedAt, DateTime.UtcNow));

        using var response = await host.PostAsync(key, McpTestHost.Initialize());
        Assert.AreEqual(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    static string Json(CallToolResult result) => result.StructuredContent is { } s ? s.GetRawText() : Text(result);

    static RelationshipEdge Edge(int fromId, int toId, string label, string toType) =>
        new()
        {
            Id = ObjectId.GenerateNewId().ToString(),
            FromId = fromId,
            ToId = toId,
            ToType = toType,
            Label = label,
            Continuity = Continuity.Canon,
            Weight = 1,
            FromRealm = Realm.Starwars,
            ToRealm = Realm.Starwars,
        };
}
