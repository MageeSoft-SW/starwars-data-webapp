using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.ApiService.Features.Chat;
using StarWarsData.ApiService.Features.InternalAuth;
using StarWarsData.Models;
using StarWarsData.Services;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Integration;

[TestClass]
[TestCategory(TestTiers.Integration)]
public class SubmissionAuditTests
{
    const string Token = "test-service-only";
    const string User = "synthetic-user";
    static readonly string Guest = new('a', 64);
    const string Prompt = "[PAGE: literal question] Synthetic 🚀\nnext line";
    const string Endpoint = "/api/chat/submissions";

    [ClassInitialize]
    public static Task Setup(TestContext _) => MongoContainerFixture.EnsureInitializedAsync();

    static async Task<WebApplication> StartAsync(SettingsOptions settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddControllers().AddApplicationPart(typeof(SubmissionsController).Assembly);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton(MongoContainerFixture.Client);
        builder.Services.AddSingleton(Options.Create(settings));
        builder.Services.AddSingleton(new InternalApiToken(Token));
        builder.Services.AddScoped<IInternalCaller, InternalCaller>();
        builder.Services.AddSingleton<SubmissionRetention>();
        builder.Services.AddScoped<SubmissionAudit>();
        builder.Services.AddSingleton<UserSettingsService>();
        builder.Services.AddSingleton<ChatSessionService>();
        builder.Services.AddHttpClient<KeycloakAdminService>();
        builder.Services.AddSingleton(sp => new ByokChatClient(
            null!,
            sp.GetRequiredService<IHttpContextAccessor>(),
            sp.GetRequiredService<UserSettingsService>(),
            _ => throw new InvalidOperationException(),
            sp.GetRequiredService<ILogger<ByokChatClient>>()
        ));
        builder.Services.AddScoped<CurrentRequestContext>();
        var app = builder.Build();
        app.UseMiddleware<InternalCallerMiddleware>();
        app.Use(AguiEnvelopeParserMiddleware.InvokeAsync);
        app.Use(
            async (ctx, next) =>
            {
                // The entire request was received, but the browser disconnected during admission.
                if (ctx.Request.Headers.ContainsKey("X-Test-Disconnect"))
                    ctx.RequestAborted = new CancellationToken(true);
                await next(ctx);
            }
        );
        app.UseMiddleware<SubmissionMiddleware>();
        app.MapControllers();
        app.MapPost("/{surface}/stream", (CurrentRequestContext context) => Results.Ok(context.Page));
        await app.StartAsync();
        return app;
    }

    static HttpClient Client(WebApplication host, string? guest = null, string? user = null)
    {
        var http = host.GetTestClient();
        http.DefaultRequestHeaders.Add(InternalCallerMiddleware.TokenHeader, Token);
        if (guest is not null)
            http.DefaultRequestHeaders.Add(ChatSubmission.GuestHeader, guest);
        if (user is not null)
            http.DefaultRequestHeaders.Add(InternalCaller.UserIdHeader, user);
        return http;
    }

    static object Body(string text, bool continuation = false)
    {
        var messages = new List<object>
        {
            new { role = "user", content = "private history" },
            new { role = "assistant", content = "private reply" },
            new { role = "user", content = "[CONTINUITY: Both] [PAGE: galaxy-map] [SELECTION: private context] " + text },
        };
        if (continuation)
        {
            var function = new { name = "sp4_open_galaxy_timeline", arguments = """{"year":382,"era":"BBY"}""" };
            var call = new
            {
                id = "call_1",
                type = "function",
                function,
            };
            messages.Add(new { role = "assistant", toolCalls = new[] { call } });
            messages.Add(
                new
                {
                    role = "tool",
                    toolCallId = call.id,
                    content = "Opening the timeline at 382 BBY.",
                }
            );
        }
        return new { messages, draft = "private draft" };
    }

    static async Task<SubmissionAudit.ExportItem[]> Export(HttpClient client)
    {
        using var response = await client.GetAsync(Endpoint);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<SubmissionAudit.ExportItem[]>())!;
    }

    [TestMethod]
    public async Task Default_AllowsLegacyAndMarkedChatWithoutRecording()
    {
        var settings = new SettingsOptions { DatabaseName = "test-chat-default" };
        Assert.IsFalse(settings.SubmissionAuditEnabled);
        await using var host = await StartAsync(settings);
        foreach (var route in new[] { "/kernel/stream", "/copilot/stream" })
        {
            using var legacy = Client(host);
            (await legacy.PostAsJsonAsync(route, Body(Prompt))).EnsureSuccessStatusCode();
            using var marked = Client(host, Guest);
            ChatSubmission.Mark(marked, Prompt.Length, auditEnabled: true);
            (await marked.PostAsJsonAsync(route, Body(Prompt))).EnsureSuccessStatusCode();
            Assert.IsEmpty(await Export(marked));
        }
    }

    [TestMethod]
    public async Task BothSurfaces_StoreOnlyProtectedNewText_EvenOnDisconnect_AndEnforceOwnership()
    {
        var settings = new SettingsOptions
        {
            DatabaseName = "test-chat-audit",
            SubmissionAuditEnabled = true,
            SubmissionRetentionDays = 2,
            CopilotTracesEnabled = false,
        };
        await using var host = await StartAsync(settings);
        var rows = MongoContainerFixture.GetDatabase(settings.DatabaseName).GetCollection<BsonDocument>(Collections.ChatSubmissions);
        foreach (var route in new[] { "kernel", "copilot" })
        foreach (var user in new[] { null, User })
        {
            using var http = Client(host, Guest, user);
            http.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.99");
            http.DefaultRequestHeaders.Add("X-Test-Disconnect", "true");
            var text = Prompt + user;
            ChatSubmission.Mark(http, text.Length, auditEnabled: true);
            var path = $"/{route}/stream";
            using var response = await http.PostAsJsonAsync(path, Body(text));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("galaxy-map", await response.Content.ReadFromJsonAsync<string>());
            (await http.PostAsJsonAsync(path, Body(text))).EnsureSuccessStatusCode();
            // A different request id must not turn a tool continuation into a new submission.
            using var followup = Client(host, Guest, user);
            ChatSubmission.Mark(followup, text.Length, auditEnabled: true);
            (await followup.PostAsJsonAsync(path, Body(text, true))).EnsureSuccessStatusCode();
        }

        var stored = await rows.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.HasCount(4, stored);
        foreach (var row in stored)
        {
            CollectionAssert.AreEquivalent(new[] { "_id", "owner", "ciphertext", "surface", "createdAt", "expiresAt" }, row.Names.ToArray());
            Assert.AreEqual(row["createdAt"].ToUniversalTime().AddDays(2), row["expiresAt"].ToUniversalTime());
            foreach (var secret in new[] { "Synthetic", "private", User, Guest, Token, "192.0.2.99", "galaxy-map" })
                Assert.DoesNotContain(secret, row.ToJson());
        }

        using var guest = Client(host, Guest);
        using var account = Client(host, user: User);
        using var other = Client(host, new string('b', 64));
        using var otherAccount = Client(host, Guest, "another-account");
        Assert.IsEmpty(await Export(other));
        Assert.IsEmpty(await Export(otherAccount));
        (await other.DeleteAsync(Endpoint)).EnsureSuccessStatusCode();
        (await otherAccount.DeleteAsync(Endpoint)).EnsureSuccessStatusCode();
        foreach (var (client, expected) in new[] { (guest, Prompt), (account, Prompt + User) })
        {
            var items = await Export(client);
            CollectionAssert.AreEquivalent(new[] { "ask", "copilot" }, items.Select(i => i.Surface).ToArray());
            Assert.IsTrue(items.All(i => i.Text == expected));
        }

        // Expired records become unreadable immediately, even before Mongo's TTL sweep.
        var indexes = await (await rows.Indexes.ListAsync()).ToListAsync();
        var ttl = indexes.Single(i => i["name"] == "expiresAt_ttl");
        Assert.AreEqual(1, ttl["key"]["expiresAt"].ToInt32());
        Assert.AreEqual(0, ttl["expireAfterSeconds"].ToInt32());
        await rows.UpdateOneAsync(new BsonDocument("_id", stored[0]["_id"]), Builders<BsonDocument>.Update.Set("expiresAt", DateTime.UtcNow.AddMinutes(-1)));
        Assert.AreEqual(3, (await Export(guest)).Length + (await Export(account)).Length);

        settings.SubmissionAuditEnabled = false;
        (await guest.DeleteAsync(Endpoint)).EnsureSuccessStatusCode();
        Assert.IsEmpty(await Export(guest));
        Assert.IsNotEmpty(await Export(account));
        (await account.DeleteAsync(Endpoint)).EnsureSuccessStatusCode();
        Assert.AreEqual(0L, await rows.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        (await guest.PostAsJsonAsync("/kernel/stream", Body(Prompt))).EnsureSuccessStatusCode();
        Assert.IsEmpty(await Export(guest));
    }

    [TestMethod]
    public async Task UnreadableSubmission_PreservesOtherSubmissionsAndProfileData_AndCanBeErased()
    {
        var settings = new SettingsOptions { SubmissionAuditEnabled = true, DatabaseName = "test-chat-unreadable" };
        await using var host = await StartAsync(settings);
        var rows = MongoContainerFixture.GetDatabase(settings.DatabaseName).GetCollection<BsonDocument>(Collections.ChatSubmissions);
        await host.Services.GetRequiredService<ChatSessionService>().SaveSessionAsync(User, new() { Title = "Saved session" });
        foreach (var (route, text) in new[] { ("kernel", "First"), ("copilot", "Damaged"), ("kernel", "Last") })
        {
            using var client = Client(host, user: User);
            ChatSubmission.Mark(client, text.Length, auditEnabled: true);
            (await client.PostAsJsonAsync($"/{route}/stream", Body(text))).EnsureSuccessStatusCode();
        }

        const string unreadable = "synthetic-invalid-ciphertext";
        await rows.UpdateOneAsync(new BsonDocument("surface", "copilot"), Builders<BsonDocument>.Update.Set("ciphertext", unreadable));
        using var account = Client(host, user: User);
        var items = await Export(account);
        CollectionAssert.AreEquivalent(new[] { "First", "Last", "[Submission text unreadable]" }, items.Select(i => i.Text).ToArray());
        Assert.AreEqual("[Submission text unreadable]", items.Single(i => i.Surface == "copilot").Text);

        var profile = await account.GetFromJsonAsync<JsonElement>("/api/user/settings/export");
        Assert.DoesNotContain(unreadable, profile.GetRawText());
        Assert.AreEqual("Saved session", profile.GetProperty("chatSessions")[0].GetProperty("title").GetString());
        CollectionAssert.AreEquivalent(items, profile.GetProperty("submissions").Deserialize<SubmissionAudit.ExportItem[]>(JsonSerializerOptions.Web)!);

        (await account.DeleteAsync(Endpoint)).EnsureSuccessStatusCode();
        Assert.AreEqual(0L, await rows.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [TestMethod]
    public async Task ConflictingTtlIndex_BlocksTheTurnWithoutAnUnboundedWrite()
    {
        var settings = new SettingsOptions { SubmissionAuditEnabled = true, DatabaseName = "test-chat-invalid-index" };
        var rows = MongoContainerFixture.GetDatabase(settings.DatabaseName).GetCollection<BsonDocument>(Collections.ChatSubmissions);
        await rows.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"), new CreateIndexOptions { Name = "expiresAt_ttl" }));
        await using var host = await StartAsync(settings);
        using var guest = Client(host, Guest);
        ChatSubmission.Mark(guest, Prompt.Length, auditEnabled: true);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await guest.PostAsJsonAsync("/kernel/stream", Body(Prompt))).StatusCode);
        Assert.AreEqual(0L, await rows.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [TestMethod]
    public async Task RejectsMissingProofAndAmbiguousInput_AndCannotUsePublicHeaders()
    {
        await using var host = await StartAsync(new SettingsOptions { SubmissionAuditEnabled = true, DatabaseName = "test-chat-rejection" });
        using var missing = Client(host, "malformed");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await missing.GetAsync(Endpoint)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await missing.DeleteAsync(Endpoint)).StatusCode);
        ChatSubmission.Mark(missing, Prompt.Length, auditEnabled: true);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await missing.PostAsJsonAsync("/copilot/stream", Body(Prompt))).StatusCode);

        using var guest = Client(host, Guest);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync("/kernel/stream", Body(Prompt))).StatusCode);
        using var withoutNotice = Client(host, user: User);
        ChatSubmission.Mark(withoutNotice, Prompt.Length, auditEnabled: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await withoutNotice.PostAsJsonAsync("/kernel/stream", Body(Prompt))).StatusCode);
        ChatSubmission.Mark(guest, Prompt.Length, auditEnabled: true);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync("/kernel/stream", new { draft = Prompt })).StatusCode);
        Assert.IsEmpty(await Export(guest));
        guest.DefaultRequestHeaders.Remove(InternalCallerMiddleware.TokenHeader);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await guest.GetAsync(Endpoint)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await guest.DeleteAsync(Endpoint)).StatusCode);
    }
}
