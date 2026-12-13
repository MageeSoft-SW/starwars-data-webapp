using System.Security.Claims;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using StarWarsData.Models.Mcp;
using StarWarsData.Services;
using StarWarsData.Services.Mcp;

namespace StarWarsData.McpServer;

/// <summary>
/// MCP request filters (spec 049 contracts): scope-based tool visibility, the <c>semantic_search</c>
/// spend caps, a per-call timeout and result-size cap, and the outcome the audit row records.
/// </summary>
public static class McpToolFilters
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
    public const int MaxResultBytes = 256 * 1024;

    /// <summary><c>tools/list</c>: hide the tools the client has no scope for.</summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListTools(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (request, ct) =>
        {
            var result = await next(request, ct);
            var scopes = Scopes(request.User);
            result.Tools = result.Tools.Where(t => scopes.Contains(McpScopes.RequiredFor(t.Name))).ToList();
            return result;
        };

    /// <summary><c>tools/call</c>: scope check, semantic caps, timeout, size cap, audit outcome.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallTool(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            var http = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
            var info = http is null ? new McpRequestInfo() : McpRequestInfo.Of(http);
            var client = http?.Items[typeof(McpClientRecord)] as McpClientRecord;
            var tool = request.Params?.Name ?? "";
            info.Tool ??= tool;

            if (client is null || !Scopes(request.User).Contains(McpScopes.RequiredFor(tool)))
            {
                info.Outcome = "denied_scope";
                McpTelemetry.Denied("scope");
                throw new McpProtocolException($"insufficient_scope: '{tool}' requires scope {McpScopes.RequiredFor(tool)}.", McpErrorCode.InvalidRequest);
            }

            var limits = request.Services!.GetRequiredService<McpUsageLimits>();
            var semantic = tool == ToolNames.GraphRAG.SemanticSearch;
            if (semantic)
            {
                var denial = limits.TryReserveSemantic(client);
                if (denial != McpUsageLimits.SemanticDenial.None)
                {
                    info.Outcome = "semantic_paused";
                    return ErrorResult(
                        new
                        {
                            error = "semantic_search_paused",
                            scope = denial == McpUsageLimits.SemanticDenial.Global ? "global" : "client",
                            resumesAt = limits.NextMidnight(),
                        }
                    );
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeout);
            CallToolResult result;
            try
            {
                result = await next(request, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (semantic)
                    limits.ReleaseSemantic(client);
                info.Outcome = "timeout";
                return ErrorResult(new { error = "timeout", seconds = (int)CallTimeout.TotalSeconds });
            }
            catch
            {
                if (semantic)
                    limits.ReleaseSemantic(client);
                info.Outcome = "error";
                throw;
            }

            if (result.IsError == true)
            {
                // A failed call (e.g. the embedding request failed) does not count against the caps.
                if (semantic)
                    limits.ReleaseSemantic(client);
                info.Outcome = "error";
                return result;
            }

            if (Size(result) > MaxResultBytes)
            {
                info.Outcome = "too_large";
                return ErrorResult(
                    new
                    {
                        error = "result_too_large",
                        maxBytes = MaxResultBytes,
                        hint = "Narrow the query: lower `limit`, add a type, label or year range.",
                    }
                );
            }

            info.Outcome = "ok";
            info.ResultCount = CountResults(result.StructuredContent);
            return result;
        };

    static HashSet<string> Scopes(ClaimsPrincipal? user) => user?.FindAll(McpClaims.Scope).Select(c => c.Value).ToHashSet(StringComparer.Ordinal) ?? [];

    static CallToolResult ErrorResult(object payload) => new() { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web) }] };

    /// <summary>Approximate payload size: the larger of the structured content and the text blocks (they carry the same JSON).</summary>
    static int Size(CallToolResult result)
    {
        var structured = result.StructuredContent is { } s ? s.GetRawText().Length : 0;
        var text = result.Content.OfType<TextContentBlock>().Sum(t => t.Text.Length);
        return Math.Max(structured, text);
    }

    /// <summary>Length of the first array at the top of the structured result (results, entities, rows…); null when there is none.</summary>
    static int? CountResults(JsonElement? structured)
    {
        if (structured is not { } root)
            return null;
        if (root.ValueKind == JsonValueKind.Array)
            return root.GetArrayLength();
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Array)
                    return property.Value.GetArrayLength();
        return null;
    }
}
