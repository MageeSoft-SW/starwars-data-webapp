using StarWarsData.ServiceDefaults;
using StarWarsData.Services;

namespace StarWarsData.McpServer;

/// <summary>
/// MCP server for external agents (spec 049, ADR-016). Composition lives in <see cref="McpServerHost"/>
/// so the Unit tier can host the exact same pipeline in-process with fakes for MongoDB and the tools.
/// An explicit, namespaced entry point (not top-level statements) keeps this assembly's Program from
/// colliding with ApiService's global <c>Program</c> that <c>WebApplicationFactory&lt;Program&gt;</c> uses.
/// </summary>
static class McpServerProgram
{
    static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddServiceDefaults();
        builder.AddMongoDBClient(connectionName: "mongodb");
        builder.AddStarWarsDataCore();
        builder.AddSwdataMcpServer();

        var app = builder.Build();

        app.MapDefaultEndpoints();
        app.UseSwdataMcpServer();

        app.Run();
    }
}
