using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services.Chat.CopilotTraces;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

[TestClass]
[TestCategory(TestTiers.Integration)]
public class SubmittedTurnTests
{
    [ClassInitialize]
    public static Task ClassSetup(TestContext _) => MongoContainerFixture.EnsureInitializedAsync();

    [TestMethod]
    public async Task AbortedStreams_PersistMetadataForBothSurfacesAndCallerTypes()
    {
        const string database = "test-submitted-turns";
        var settings = Options.Create(new SettingsOptions { DatabaseName = database, CopilotTraceRetentionDays = 3 });
        var sink = new MongoCopilotTraceSink(MongoContainerFixture.Client, settings);
        await using var services = new ServiceCollection().AddSingleton<ICopilotTraceSink>(sink).AddSingleton(settings).BuildServiceProvider();
        var rows = MongoContainerFixture.GetDatabase(database).GetCollection<BsonDocument>(Collections.CopilotTraces);
        foreach (var route in new[] { "kernel", "copilot" })
        foreach (var signedIn in new[] { false, true })
        {
            var ctx = new DefaultHttpContext { RequestServices = services };
            ctx.Items[CopilotTraceMiddleware.AuthenticatedKey] = signedIn;
            ctx.Request.Method = "POST";
            ctx.Request.Path = $"/{route}/stream";
            ctx.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { messages = new[] { new { role = "user", content = "synthetic question" } } }));
            await CopilotTraceMiddleware.InvokeAsync(ctx, c =>
            {
                c.RequestAborted = new CancellationToken(true);
                return Task.CompletedTask;
            });
        }

        // The sink is independent of the cancelled HTTP request and finishes asynchronously.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await rows.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: timeout.Token) < 4)
            await Task.Delay(25, timeout.Token);
        var stored = await rows.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(timeout.Token);
        Assert.HasCount(4, stored);
        CollectionAssert.AreEquivalent(
            new[] { "ask:True", "ask:False", "copilot:True", "copilot:False" },
            stored.Select(row => $"{row["surface"].AsString}:{row["authenticated"].AsBoolean}").ToArray()
        );
        foreach (var row in stored)
        {
            Assert.AreEqual("cancelled", row["outcome"].AsString);
            Assert.IsFalse(row["continuation"].AsBoolean);
            Assert.AreEqual(row["createdAt"].ToUniversalTime().AddDays(3), row["expiresAt"].ToUniversalTime());
            Assert.DoesNotContain("synthetic question", row.ToJson());
        }
    }
}
