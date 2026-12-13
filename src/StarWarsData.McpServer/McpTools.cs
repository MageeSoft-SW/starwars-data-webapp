using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.McpServer;

/// <summary>Supplies the data tools McpServer publishes. Production: <see cref="CatalogMcpToolSource"/>.</summary>
public interface IMcpToolSource
{
    IReadOnlyList<AIFunction> GetTools();
}

/// <summary>
/// The agents' own tool functions from <see cref="AgentToolCatalog.BuildMcpTools"/> (spec 049):
/// toolkits built once, like <c>CopilotAgent.Build</c>, with <see cref="McpClientToolFilterContext"/>
/// so continuity follows the calling client instead of a site filter.
/// </summary>
public sealed class CatalogMcpToolSource(
    KnowledgeGraphQueryService kg,
    SemanticSearchService search,
    IMongoClient mongoClient,
    IOptions<SettingsOptions> settings,
    IHttpContextAccessor httpContextAccessor,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
    ILoggerFactory loggerFactory
) : IMcpToolSource
{
    readonly Lazy<IReadOnlyList<AIFunction>> _tools = new(() =>
    {
        var db = settings.Value.DatabaseName;
        var filter = new McpClientToolFilterContext(httpContextAccessor);
        var pages = mongoClient.GetDatabase(db).GetCollection<BsonDocument>(Collections.Pages);
        return AgentToolCatalog
            .BuildMcpTools(
                new GraphRAGToolkit(kg, search, mongoClient, db, httpContextAccessor, filter),
                new KGAnalyticsToolkit(kg, mongoClient, db, filter),
                new StarWarsWikiSearchProvider(pages, loggerFactory),
                jsonOptions.Value.SerializerOptions,
                filter
            )
            .OfType<AIFunction>()
            .ToList();
    });

    public IReadOnlyList<AIFunction> GetTools() => _tools.Value;
}

/// <summary>
/// Continuity for MCP tool calls: the authenticated client's configured default
/// (<c>default_continuity</c> claim), or none. There is no realm filter on MCP.
/// </summary>
public sealed class McpClientToolFilterContext(IHttpContextAccessor httpContextAccessor) : IToolFilterContext
{
    public Continuity? Continuity =>
        httpContextAccessor.HttpContext?.User.FindFirstValue(McpClaims.DefaultContinuity) is { } value
        && Enum.TryParse<Continuity>(value, ignoreCase: true, out var c)
        && c is Models.Entities.Continuity.Canon or Models.Entities.Continuity.Legends
            ? c
            : null;

    public Realm? Realm => null;
}

/// <summary>Wraps the tool functions as MCP tools, read-only and closed-world.</summary>
public static class McpToolFactory
{
    /// <summary>The 11 names <see cref="AgentToolCatalog.BuildMcpTools"/> returns (contracts/mcp-tools.md).</summary>
    public static readonly IReadOnlyList<string> ToolNames =
    [
        Services.ToolNames.GraphRAG.SearchEntities,
        Services.ToolNames.GraphRAG.GetEntityDetails,
        Services.ToolNames.GraphRAG.GetRelationships,
        Services.ToolNames.GraphRAG.FindEntitiesByYear,
        Services.ToolNames.GraphRAG.GetGalaxyYear,
        Services.ToolNames.GraphRAG.SemanticSearch,
        Services.ToolNames.KGAnalytics.CountEntities,
        Services.ToolNames.KGAnalytics.TopConnectedEntities,
        Services.ToolNames.KGAnalytics.CountByYearRange,
        Services.ToolNames.KGAnalytics.DescribeSchema,
        Services.ToolNames.Wiki.KeywordSearch,
    ];

    public static McpServerTool Create(AIFunction function) =>
        McpServerTool.Create(
            function,
            new McpServerToolCreateOptions
            {
                ReadOnly = true,
                Idempotent = true,
                Destructive = false,
                OpenWorld = false,
                UseStructuredContent = true,
            }
        );
}

/// <summary>Server identity and the short instructions every client receives (data facts only, ADR-015).</summary>
public static class McpServerIdentity
{
    public const string Name = "swdata";
    public const string Title = "swdata.ai Star Wars knowledge";

    public const string Instructions =
        "Star Wars knowledge from swdata.ai: a knowledge graph built from Wookieepedia infoboxes (Canon and Legends), "
        + "article search, and a galaxy map by year. Years are integers: negative = BBY, positive = ABY. Resolve names with "
        + "search_entities before using pageIds elsewhere; describe_schema lists types and relationship labels. Results carry "
        + "wikiUrl links for citation and a `note` when something was clamped or fell back.";

    public static string Version =>
        typeof(McpServerIdentity).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute v, ..]
            ? v.InformationalVersion.Split('+')[0]
            : "0.0.0";
}
