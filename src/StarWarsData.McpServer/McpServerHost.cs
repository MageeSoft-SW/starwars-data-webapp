using Microsoft.AspNetCore.Authentication;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using StarWarsData.Services.Mcp;

namespace StarWarsData.McpServer;

/// <summary>
/// Composition of the MCP server (spec 049, ADR-016). Program.cs calls these with the real MongoDB
/// client and <c>AddStarWarsDataCore</c>; the Unit tier calls them on an in-process host and
/// replaces <see cref="IMcpToolSource"/>, <see cref="IMcpClientStore"/>, <see cref="IMcpAuditSink"/>
/// and <see cref="ICloudflareAccessValidator"/> with fakes.
/// </summary>
public static class McpServerHost
{
    public const string Endpoint = "/mcp";
    public const string AuthorizationPolicy = "mcp-client";

    public static TBuilder AddSwdataMcpServer<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        services.AddHttpClient(CloudflareAccessValidator.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<McpKeyPepper>();
        services.AddSingleton<IMcpClientStore, McpClientStore>();
        services.AddSingleton<IMcpAuditSink, MongoMcpAuditSink>();
        services.AddSingleton<ICloudflareAccessValidator, CloudflareAccessValidator>();
        services.AddSingleton<McpFailedAuthLimiter>();
        services.AddSingleton<McpUsageLimits>();
        services.AddHostedService<McpGlobalCapInitializer>();
        services.AddSingleton<IMcpToolSource, CatalogMcpToolSource>();

        services.AddAuthentication(McpApiKeyAuthenticationHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, McpApiKeyAuthenticationHandler>(McpApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder().AddPolicy(AuthorizationPolicy, p => p.RequireAuthenticatedUser().RequireClaim(McpClaims.ClientId));

        // One DI-registered McpServerTool per name; the SDK collects them into the tool collection.
        foreach (var name in McpToolFactory.ToolNames)
            services.AddSingleton(sp => McpToolFactory.Create(sp.GetRequiredService<IMcpToolSource>().GetTools().Single(t => t.Name == name)));

        services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new()
                {
                    Name = McpServerIdentity.Name,
                    Title = McpServerIdentity.Title,
                    Version = McpServerIdentity.Version,
                };
                o.ServerInstructions = McpServerIdentity.Instructions;
            })
            // Stateless (no Mcp-Session-Id), the 2026-07-28 model; legacy initialize clients are still answered.
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithRequestFilters(f => f.AddListToolsFilter(McpToolFilters.ListTools).AddCallToolFilter(McpToolFilters.CallTool));

        return builder;
    }

    public static WebApplication UseSwdataMcpServer(this WebApplication app)
    {
        // Fail at startup, not on the first request, when the pepper is missing outside Development.
        _ = app.Services.GetRequiredService<McpKeyPepper>();

        // Order matters: the guard (edge checks, IP throttle) runs BEFORE authentication so a refused
        // request never reaches the client lookup. UseAuthentication must be called on the app itself —
        // otherwise WebApplication auto-inserts it at the very start of the pipeline, ahead of the guard.
        app.UseWhen(c => c.Request.Path.StartsWithSegments(Endpoint), branch => branch.UseMiddleware<McpRequestGuard>());
        app.UseAuthentication();
        app.UseWhen(c => c.Request.Path.StartsWithSegments(Endpoint), branch => branch.UseMiddleware<McpClientRateLimitMiddleware>());
        app.UseAuthorization();
        app.MapMcp(Endpoint).RequireAuthorization(AuthorizationPolicy);
        return app;
    }
}
