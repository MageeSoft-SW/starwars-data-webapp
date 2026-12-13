using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.McpServer;
using StarWarsData.Models;
using StarWarsData.Models.Mcp;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.Mcp;

namespace StarWarsData.Tests.Infrastructure;

/// <summary>
/// The real McpServer pipeline (<see cref="McpServerHost"/>) on an in-process TestServer, with fakes
/// for everything that would touch MongoDB, OpenAI or Cloudflare. Tools are counting fakes with the
/// production names (or, with <c>realTools</c>, the real catalog functions over a dead MongoDB — fine
/// for <c>tools/list</c>, never called).
/// </summary>
public sealed class McpTestHost : IAsyncDisposable
{
    public const string Pepper = "unit-test-pepper";
    public const string InternalIp = "10.20.0.5";
    public const string PublicIp = "203.0.113.7";

    readonly WebApplication _app;

    McpTestHost(WebApplication app, FakeClientStore store, FakeAuditSink audit, FakeAccess access, FakeTools? tools)
    {
        _app = app;
        Store = store;
        Audit = audit;
        Access = access;
        Tools = tools;
    }

    public FakeClientStore Store { get; }
    public FakeAuditSink Audit { get; }
    public FakeAccess Access { get; }
    public FakeTools? Tools { get; }

    /// <summary>Remote address the next requests appear to come from.</summary>
    public string RemoteIp { get; set; } = InternalIp;

    /// <param name="realTools">Serve the production tool functions over a dead MongoDB (tools/list only).</param>
    /// <param name="mongo">
    /// Integration mode: the production tool source, client store and audit sink against this MongoDB
    /// (database <paramref name="database"/>); only Cloudflare Access is faked. Register clients with
    /// <see cref="AddClientAsync"/>.
    /// </param>
    public static async Task<McpTestHost> StartAsync(Action<SettingsOptions>? configure = null, bool realTools = false, IMongoClient? mongo = null, string database = "unit")
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.Configure<SettingsOptions>(o =>
        {
            o.DatabaseName = database;
            o.McpKeyPepper = Pepper;
            o.McpInternalNetworks = ["10.20.0.0/16"];
            configure?.Invoke(o);
        });
        builder.AddSwdataMcpServer();

        var store = new FakeClientStore();
        var audit = new FakeAuditSink();
        var access = new FakeAccess();
        FakeTools? tools = null;
        builder.Services.AddSingleton<ICloudflareAccessValidator>(access);
        if (mongo is null)
        {
            tools = realTools ? null : new FakeTools();
            builder.Services.AddSingleton<IMcpClientStore>(store);
            builder.Services.AddSingleton<IMcpAuditSink>(audit);
            builder.Services.AddSingleton<IMcpToolSource>(tools is null ? new RealCatalogTools() : tools);
        }
        else
        {
            // Production registrations (CatalogMcpToolSource, McpClientStore, MongoMcpAuditSink) stay;
            // supply what AddStarWarsDataCore + AddMongoDBClient provide in Program.cs.
            builder.Services.AddSingleton(mongo);
            builder.Services.AddSingleton<KnowledgeGraphQueryService>();
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>, NoOpEmbeddingGenerator>();
            builder.Services.AddSingleton<SemanticSearchService>();
        }

        var app = builder.Build();
        McpTestHost? host = null;
        app.Use(
            (ctx, next) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Parse(host!.RemoteIp);
                return next(ctx);
            }
        );
        app.UseSwdataMcpServer();
        host = new McpTestHost(app, store, audit, access, tools) { _mongo = mongo, _database = database };
        await app.StartAsync();
        return host;
    }

    IMongoClient? _mongo;
    string _database = "unit";

    /// <summary>Integration mode: inserts a client into <c>admin.mcp_clients</c> and returns its key.</summary>
    public async Task<string> AddClientAsync(string id, string[]? scopes = null)
    {
        var (key, keyId, secret) = McpApiKey.Generate();
        var now = DateTime.UtcNow;
        await _mongo!
            .GetDatabase(_database)
            .GetCollection<McpClientRecord>(Collections.McpClients)
            .InsertOneAsync(
                new McpClientRecord
                {
                    Id = id,
                    Name = id,
                    KeyId = keyId,
                    KeyHash = McpApiKey.Hash(Pepper, secret),
                    KeyCreatedAt = now,
                    ExpiresAt = now.AddDays(90),
                    Scopes = [.. scopes ?? McpScopes.All],
                    CreatedAt = now,
                    UpdatedAt = now,
                }
            );
        return key;
    }

    /// <summary>Registers a client and returns its key.</summary>
    public string AddClient(string id, string[]? scopes = null, Action<McpClientRecord>? configure = null)
    {
        var (key, keyId, secret) = McpApiKey.Generate();
        var record = new McpClientRecord
        {
            Id = id,
            Name = id,
            KeyId = keyId,
            KeyHash = McpApiKey.Hash(Pepper, secret),
            KeyCreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(90),
            Scopes = [.. scopes ?? McpScopes.All],
        };
        configure?.Invoke(record);
        Store.Clients[keyId] = record;
        return key;
    }

    public HttpClient CreateHttpClient(string? key = null)
    {
        var http = _app.GetTestServer().CreateClient();
        if (key is not null)
            http.DefaultRequestHeaders.Authorization = new("Bearer", key);
        return http;
    }

    public Task<McpClient> ConnectAsync(string? key) =>
        McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
                CreateHttpClient(key),
                NullLoggerFactory.Instance,
                ownsHttpClient: true
            ),
            loggerFactory: NullLoggerFactory.Instance
        );

    /// <summary>A raw JSON-RPC POST, as an MCP client sends it.</summary>
    public Task<HttpResponseMessage> PostAsync(string? key, object body, string protocolVersion = "2025-06-18", Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
        configure?.Invoke(request);
        return CreateHttpClient(key).SendAsync(request);
    }

    public static object Initialize(int id = 1) =>
        new
        {
            jsonrpc = "2.0",
            id,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "unit-client", version = "1.0" },
            },
        };

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    // ── Fakes ────────────────────────────────────────────────────────────

    public sealed class FakeClientStore : IMcpClientStore
    {
        public ConcurrentDictionary<string, McpClientRecord> Clients { get; } = new();
        public int Lookups;

        public Task<McpClientRecord?> FindByKeyIdAsync(string keyId, CancellationToken ct)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult(Clients.TryGetValue(keyId, out var c) ? c : null);
        }

        public void Touch(string clientId) { }
    }

    public sealed class FakeAuditSink : IMcpAuditSink
    {
        public ConcurrentQueue<McpAuditRecord> Rows { get; } = new();
        public long SemanticUsedBeforeStart;

        public Task WriteAsync(McpAuditRecord record, CancellationToken ct)
        {
            Rows.Enqueue(record);
            return Task.CompletedTask;
        }

        public Task<long> CountSemanticOkSinceAsync(DateTime sinceUtc, CancellationToken ct) => Task.FromResult(SemanticUsedBeforeStart);

        /// <summary>Audit rows are written fire-and-forget after the response; wait briefly for them.</summary>
        public async Task<List<McpAuditRecord>> WaitForAsync(int count)
        {
            for (var i = 0; i < 100 && Rows.Count < count; i++)
                await Task.Delay(20);
            return [.. Rows];
        }
    }

    public sealed class FakeAccess : ICloudflareAccessValidator
    {
        public const string ValidAssertion = "valid-cf-access-assertion";

        public Task<bool> IsValidAsync(string? assertion, CancellationToken ct) => Task.FromResult(assertion == ValidAssertion);
    }

    /// <summary>Counting stand-ins for the 11 tools. Any call means data work happened.</summary>
    public sealed class FakeTools : IMcpToolSource
    {
        readonly List<AIFunction> _tools;
        public int Calls;
        public Func<string, Task<object>>? SemanticBehaviour;

        public FakeTools()
        {
            _tools = McpToolFactory
                .ToolNames.Select(name =>
                    name == ToolNames.GraphRAG.SemanticSearch
                        ? AIFunctionFactory.Create(
                            async (string query) =>
                            {
                                Interlocked.Increment(ref Calls);
                                return SemanticBehaviour is null ? new { query, results = new[] { new { title = "Anakin Skywalker", text = "…" } } } : await SemanticBehaviour(query);
                            },
                            name,
                            "fake semantic"
                        )
                        : AIFunctionFactory.Create(
                            (List<string>? names = null, string? query = null, int? limit = null) =>
                            {
                                Interlocked.Increment(ref Calls);
                                return new { results = new[] { new { pageId = 1, name = "Dooku" }, new { pageId = 2, name = "Yoda" } } };
                            },
                            name,
                            $"fake {name}"
                        )
                )
                .ToList();
        }

        public IReadOnlyList<AIFunction> GetTools() => _tools;
    }

    /// <summary>The production catalog over a MongoDB that is never reached (tools/list only).</summary>
    sealed class RealCatalogTools : IMcpToolSource
    {
        public static readonly IMongoClient DeadMongo = new MongoClient("mongodb://localhost:1/?serverSelectionTimeoutMS=200");

        public IReadOnlyList<AIFunction> GetTools() => Build();

        public static List<AIFunction> Build()
        {
            var kg = new KnowledgeGraphQueryService(DeadMongo, Options.Create(new SettingsOptions { DatabaseName = "unit" }));
            return AgentToolCatalog
                .BuildMcpTools(
                    new GraphRAGToolkit(kg, null!, DeadMongo, "unit"),
                    new KGAnalyticsToolkit(kg, DeadMongo, "unit"),
                    new StarWarsWikiSearchProvider(DeadMongo.GetDatabase("unit").GetCollection<BsonDocument>(Collections.Pages), NullLoggerFactory.Instance),
                    JsonSerializerOptions.Web,
                    FixedToolFilterContext.None
                )
                .OfType<AIFunction>()
                .ToList();
        }
    }

    public static List<AIFunction> BuildRealCatalog() => RealCatalogTools.Build();
}
