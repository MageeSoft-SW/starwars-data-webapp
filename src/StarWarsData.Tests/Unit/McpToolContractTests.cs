using System.Text.Json;
using System.Text.Json.Nodes;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// The external MCP tool contract (spec 049 SC-003). What <c>tools/list</c> serves is the agents' own
/// tool functions — same names, descriptions and input schemas — and it matches the committed
/// snapshot <c>specs/049-mcp-server-external-agents/contracts/mcp-tools.snapshot.json</c>, so any change
/// to a shared tool's wording or parameters is a deliberate, reviewed change for external clients too.
/// Regenerate with <c>UPDATE_MCP_SNAPSHOT=1</c>.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class McpToolContractTests
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [TestMethod]
    public async Task Served_tools_equal_the_agent_functions()
    {
        await using var host = await McpTestHost.StartAsync(realTools: true);
        await using var client = await host.ConnectAsync(host.AddClient("contract"));
        var served = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool);

        foreach (var fn in McpTestHost.BuildRealCatalog())
        {
            Assert.IsTrue(served.TryGetValue(fn.Name, out var tool), fn.Name);
            Assert.AreEqual(fn.Description, tool.Description, fn.Name);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(fn.JsonSchema.GetRawText()), JsonNode.Parse(tool.InputSchema.GetRawText())), $"{fn.Name} input schema differs from the agent tool");
        }
        Assert.HasCount(11, served);
    }

    [TestMethod]
    public async Task Served_tools_match_the_committed_snapshot()
    {
        await using var host = await McpTestHost.StartAsync(realTools: true);
        await using var client = await host.ConnectAsync(host.AddClient("contract"));
        var tools = (await client.ListToolsAsync()).Select(t => t.ProtocolTool).OrderBy(t => t.Name, StringComparer.Ordinal);

        var snapshot = new JsonArray(
            tools
                .Select(t =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["name"] = t.Name,
                            ["description"] = t.Description?.ReplaceLineEndings("\n"),
                            ["inputSchema"] = JsonNode.Parse(t.InputSchema.GetRawText()),
                            ["outputSchema"] = t.OutputSchema is { } o ? JsonNode.Parse(o.GetRawText()) : null,
                            ["annotations"] = JsonNode.Parse(JsonSerializer.Serialize(t.Annotations, ModelContextProtocol.McpJsonUtilities.DefaultOptions)),
                        }
                )
                .ToArray()
        );
        var actual = snapshot.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n";

        var path = Path.Combine(RepoRoot(), "specs", "049-mcp-server-external-agents", "contracts", "mcp-tools.snapshot.json");
        if (Environment.GetEnvironmentVariable("UPDATE_MCP_SNAPSHOT") == "1")
        {
            File.WriteAllText(path, actual);
            return;
        }

        Assert.IsTrue(File.Exists(path), $"Missing {path}. Run with UPDATE_MCP_SNAPSHOT=1 to create it.");
        var expected = File.ReadAllText(path).ReplaceLineEndings("\n");
        Assert.AreEqual(expected, actual, "The MCP tool contract changed. If intended, regenerate with UPDATE_MCP_SNAPSHOT=1 and review the diff (external clients see it).");
    }

    /// <summary>
    /// Tool DTOs omit null members (WhenWritingNull). A served output schema that still lists a nullable
    /// member as required makes validating clients reject real results; OpenClaw did, on a
    /// <c>search_entities</c> match without <c>startYear</c> (2026-12-13).
    /// </summary>
    [TestMethod]
    public async Task Output_schemas_never_require_a_nullable_member()
    {
        await using var host = await McpTestHost.StartAsync(realTools: true);
        await using var client = await host.ConnectAsync(host.AddClient("contract"));
        var offenders = new List<string>();

        foreach (var tool in (await client.ListToolsAsync()).Select(t => t.ProtocolTool))
            if (tool.OutputSchema is { } schema)
                Walk(JsonNode.Parse(schema.GetRawText()), tool.Name);

        Assert.IsEmpty(offenders, "Nullable members listed as required: " + string.Join(", ", offenders));

        void Walk(JsonNode? node, string path)
        {
            if (node is JsonObject obj)
            {
                if (obj["properties"] is JsonObject props && obj["required"] is JsonArray required)
                    foreach (var name in required.Select(r => r!.GetValue<string>()))
                        if (props[name]?["type"] is JsonArray types && types.Any(t => t?.GetValue<string>() == "null"))
                            offenders.Add($"{path}.{name}");
                foreach (var (key, child) in obj)
                    Walk(child, $"{path}/{key}");
            }
            else if (node is JsonArray arr)
                foreach (var child in arr)
                    Walk(child, path);
        }
    }

    [TestMethod]
    public void OptionalNullableMembers_keeps_non_nullable_members_required()
    {
        var schema = JsonSerializer.SerializeToElement(
            JsonNode.Parse(
                """
                {"type":"object","properties":{
                  "a":{"type":"integer"},
                  "b":{"type":["integer","null"]},
                  "c":{"type":"array","items":{"type":"object","properties":{"x":{"type":"string"},"y":{"type":["string","null"]}},"required":["x","y"]}}},
                 "required":["a","b","c"]}
                """
            )
        );

        var result = JsonNode.Parse(StarWarsData.McpServer.McpToolFactory.OptionalNullableMembers(schema).GetRawText())!;

        Assert.AreEqual("""["a","c"]""", result["required"]!.ToJsonString());
        Assert.AreEqual("""["x"]""", result["properties"]!["c"]!["items"]!["required"]!.ToJsonString());
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "specs")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
        throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }
}
