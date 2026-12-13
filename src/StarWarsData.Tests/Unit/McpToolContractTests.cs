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

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "specs")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
        throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }
}
