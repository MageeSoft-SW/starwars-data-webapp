using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using StarWarsData.McpServer;
using StarWarsData.Services;
using StarWarsData.Services.Mcp;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>Protocol surface of the MCP server (spec 049 US1): stateless 2026-07-28 plus legacy initialize.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class McpProtocolTests
{
    [TestMethod]
    public async Task SdkClient_connects_lists_the_eleven_tools_and_calls_one()
    {
        await using var host = await McpTestHost.StartAsync();
        await using var client = await host.ConnectAsync(host.AddClient("openclaw"));

        Assert.AreEqual(McpServerIdentity.Name, client.ServerInfo?.Name);
        StringAssert.Contains(client.ServerInstructions ?? "", "negative = BBY");

        var tools = await client.ListToolsAsync();
        CollectionAssert.AreEquivalent(McpToolFactory.ToolNames.ToList(), tools.Select(t => t.Name).ToList());

        var result = await client.CallToolAsync(ToolNames.GraphRAG.SearchEntities, new Dictionary<string, object?> { ["names"] = new[] { "Count Dooku" } });
        Assert.IsFalse(result.IsError ?? false, string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        Assert.AreEqual(1, host.Tools!.Calls);
    }

    [TestMethod]
    public async Task Every_tool_is_annotated_read_only_and_closed_world()
    {
        await using var host = await McpTestHost.StartAsync();
        await using var client = await host.ConnectAsync(host.AddClient("c"));

        foreach (var tool in await client.ListToolsAsync())
        {
            var a = tool.ProtocolTool.Annotations;
            Assert.IsNotNull(a, tool.Name);
            Assert.IsTrue(a.ReadOnlyHint == true && a.IdempotentHint == true && a.DestructiveHint == false && a.OpenWorldHint == false, tool.Name);
        }
    }

    [TestMethod]
    public async Task Legacy_initialize_is_answered_without_a_session()
    {
        await using var host = await McpTestHost.StartAsync();
        var key = host.AddClient("legacy");

        using var init = await host.PostAsync(key, McpTestHost.Initialize());
        Assert.AreEqual(HttpStatusCode.OK, init.StatusCode, await init.Content.ReadAsStringAsync());
        Assert.IsFalse(init.Headers.Contains("Mcp-Session-Id"), "stateless: no session id");
        StringAssert.Contains(await init.Content.ReadAsStringAsync(), "\"swdata\"");

        using var list = await host.PostAsync(
            key,
            new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/list",
            }
        );
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        StringAssert.Contains(await list.Content.ReadAsStringAsync(), "search_entities");
    }

    [TestMethod]
    public async Task Get_on_the_endpoint_is_not_a_stream()
    {
        await using var host = await McpTestHost.StartAsync();
        using var response = await host.CreateHttpClient(host.AddClient("c")).GetAsync("/mcp");
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }
}

/// <summary>"Nobody gets free usage" (spec 049 US2): every refusal happens before any data work.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class McpAuthTests
{
    [TestMethod]
    public async Task No_key_is_refused_with_bearer_challenge_and_no_body()
    {
        await using var host = await McpTestHost.StartAsync();
        using var response = await host.PostAsync(key: null, McpTestHost.Initialize());

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.AreEqual("", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, host.Tools!.Calls);
    }

    [TestMethod]
    [DataRow("malformed")]
    [DataRow("wrong-secret")]
    [DataRow("revoked")]
    [DataRow("expired")]
    [DataRow("unknown")]
    public async Task Bad_keys_are_refused_identically(string kind)
    {
        await using var host = await McpTestHost.StartAsync();
        var good = host.AddClient("c", configure: r =>
        {
            if (kind == "revoked")
                r.RevokedAt = DateTime.UtcNow.AddMinutes(-1);
            if (kind == "expired")
                r.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        });
        var key = kind switch
        {
            "malformed" => "swd_mcp_nope",
            "wrong-secret" => good[..^1] + (good[^1] == 'a' ? 'b' : 'a'),
            "unknown" => McpApiKey.Generate().Key,
            _ => good,
        };

        using var response = await host.PostAsync(
            key,
            new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "search_entities", arguments = new { names = new[] { "x" } } },
            }
        );

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, host.Tools!.Calls, "no tool may run for a refused key");
    }

    [TestMethod]
    public async Task Public_path_needs_the_Cloudflare_Access_assertion_even_with_a_valid_key()
    {
        await using var host = await McpTestHost.StartAsync();
        host.RemoteIp = McpTestHost.PublicIp;
        var key = host.AddClient("c");

        using var withoutAssertion = await host.PostAsync(key, McpTestHost.Initialize());
        Assert.AreEqual(HttpStatusCode.Unauthorized, withoutAssertion.StatusCode);
        Assert.AreEqual(0, host.Store.Lookups, "the key is not even looked up before the edge check passes");

        using var withAssertion = await host.PostAsync(key, McpTestHost.Initialize(), configure: r => r.Headers.Add("Cf-Access-Jwt-Assertion", McpTestHost.FakeAccess.ValidAssertion));
        Assert.AreEqual(HttpStatusCode.OK, withAssertion.StatusCode);
    }

    [TestMethod]
    public async Task Internal_network_traffic_that_came_through_the_tunnel_counts_as_public()
    {
        // cloudflared may sit on the internal network; anything carrying Cloudflare headers is public.
        await using var host = await McpTestHost.StartAsync();
        using var response = await host.PostAsync(host.AddClient("c"), McpTestHost.Initialize(), configure: r => r.Headers.Add("Cf-Ray", "8a1b2c3d4e5f-LHR"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Foreign_origin_is_refused()
    {
        await using var host = await McpTestHost.StartAsync();
        using var response = await host.PostAsync(host.AddClient("c"), McpTestHost.Initialize(), configure: r => r.Headers.Add("Origin", "https://evil.example"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task Oversized_body_is_refused()
    {
        await using var host = await McpTestHost.StartAsync();
        var big = new string('x', (int)McpRequestGuard.MaxBodyBytes + 10);
        using var response = await host.PostAsync(
            host.AddClient("c"),
            new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "keyword_search", arguments = new { query = big } },
            }
        );
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.AreEqual(0, host.Tools!.Calls);
    }

    [TestMethod]
    public async Task Repeated_failures_block_the_ip()
    {
        await using var host = await McpTestHost.StartAsync();
        for (var i = 0; i < McpFailedAuthLimiter.MaxFailures; i++)
        {
            using var r = await host.PostAsync("swd_mcp_bad", McpTestHost.Initialize());
            Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        using var blocked = await host.PostAsync(host.AddClient("c"), McpTestHost.Initialize());
        Assert.AreEqual(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.IsNotNull(blocked.Headers.RetryAfter);
    }

    [TestMethod]
    public async Task Kg_only_client_cannot_see_or_call_semantic_search()
    {
        await using var host = await McpTestHost.StartAsync();
        await using var client = await host.ConnectAsync(host.AddClient("kg-only", [McpScopes.KgRead]));

        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();
        Assert.HasCount(10, names);
        CollectionAssert.DoesNotContain(names, ToolNames.GraphRAG.SemanticSearch);

        var ex = await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync(ToolNames.GraphRAG.SemanticSearch, new Dictionary<string, object?> { ["query"] = "why" }).AsTask());
        StringAssert.Contains(ex.Message, "insufficient_scope");
        Assert.AreEqual(0, host.Tools!.Calls);
    }

    [TestMethod]
    public void Key_format_round_trips_and_hash_verifies_in_fixed_time()
    {
        var (key, keyId, secret) = McpApiKey.Generate();
        Assert.IsTrue(McpApiKey.TryParse(key, out var parsedId, out var parsedSecret));
        Assert.AreEqual(keyId, parsedId);
        Assert.AreEqual(secret, parsedSecret);
        var hash = McpApiKey.Hash("p", secret);
        Assert.IsTrue(McpApiKey.Verify("p", secret, hash));
        Assert.IsFalse(McpApiKey.Verify("other-pepper", secret, hash));
        Assert.IsFalse(McpApiKey.TryParse(key + "x", out _, out _));
        Assert.IsFalse(McpApiKey.TryParse(key.Replace("swd_mcp_", "swd_xxx_"), out _, out _));
    }
}

/// <summary>Limits, spend caps and the metadata-only audit log (spec 049 US3).</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class McpLimitsAndAuditTests
{
    [TestMethod]
    public async Task Per_minute_budget_returns_429_with_retry_after()
    {
        await using var host = await McpTestHost.StartAsync();
        var key = host.AddClient("c", configure: r => r.Limits.CallsPerMinute = 3);

        for (var i = 0; i < 3; i++)
        {
            using var ok = await host.PostAsync(key, McpTestHost.Initialize(i));
            Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        }
        using var limited = await host.PostAsync(key, McpTestHost.Initialize(9));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.IsNotNull(limited.Headers.RetryAfter);
        StringAssert.Contains(await limited.Content.ReadAsStringAsync(), "callsPerMinute");
    }

    [TestMethod]
    public async Task Semantic_cap_pauses_only_semantic_search()
    {
        await using var host = await McpTestHost.StartAsync();
        await using var client = await host.ConnectAsync(host.AddClient("c", configure: r => r.Limits.SemanticPerDay = 2));

        for (var i = 0; i < 2; i++)
            Assert.IsFalse((await Semantic(client)).IsError ?? false);
        var paused = await Semantic(client);
        Assert.IsTrue(paused.IsError);
        StringAssert.Contains(Text(paused), "semantic_search_paused");
        StringAssert.Contains(Text(paused), "\"client\"");

        var other = await client.CallToolAsync(ToolNames.GraphRAG.SearchEntities, new Dictionary<string, object?> { ["names"] = new[] { "Yoda" } });
        Assert.IsFalse(other.IsError ?? false, "the free tools keep working");
    }

    [TestMethod]
    public async Task Global_cap_counts_embeddings_used_before_a_restart()
    {
        await using var host = await McpTestHost.StartAsync(o => o.McpGlobalEmbeddingsPerDay = 1);
        await using var client = await host.ConnectAsync(host.AddClient("c"));

        Assert.IsFalse((await Semantic(client)).IsError ?? false);
        var paused = await Semantic(client);
        Assert.IsTrue(paused.IsError);
        StringAssert.Contains(Text(paused), "\"global\"");
    }

    [TestMethod]
    public async Task Failed_embedding_is_not_counted_against_the_cap()
    {
        await using var host = await McpTestHost.StartAsync();
        host.Tools!.SemanticBehaviour = _ => throw new InvalidOperationException("embedding service down");
        await using var client = await host.ConnectAsync(host.AddClient("c", configure: r => r.Limits.SemanticPerDay = 1));

        Assert.IsTrue((await Semantic(client)).IsError);
        host.Tools.SemanticBehaviour = null;
        Assert.IsFalse((await Semantic(client)).IsError ?? false, "the failed call was refunded");
    }

    [TestMethod]
    public async Task Audit_rows_hold_argument_shapes_never_values()
    {
        const string canary = "canary-7f3a9-do-not-store";
        await using var host = await McpTestHost.StartAsync();
        await using var client = await host.ConnectAsync(host.AddClient("auditor"));

        await client.CallToolAsync(ToolNames.Wiki.KeywordSearch, new Dictionary<string, object?> { ["query"] = canary, ["limit"] = 5 });

        var rows = await host.Audit.WaitForAsync(count: 1);
        var call = rows.Single(r => r.Method == "tools/call");
        Assert.AreEqual("auditor", call.ClientId);
        Assert.AreEqual(ToolNames.Wiki.KeywordSearch, call.Tool);
        Assert.AreEqual("ok", call.Outcome);
        Assert.AreEqual(2, call.ResultCount);
        Assert.AreEqual(McpRequestInfo.Internal, call.Path);
        var query = call.Args!.Single(a => a.Name == "query");
        Assert.AreEqual("string", query.Kind);
        Assert.AreEqual(canary.Length, query.Length);

        var stored = JsonSerializer.Serialize(rows);
        Assert.DoesNotContain(canary, stored, "argument values must never be stored");
    }

    static Task<CallToolResult> Semantic(McpClient client) => client.CallToolAsync(ToolNames.GraphRAG.SemanticSearch, new Dictionary<string, object?> { ["query"] = "why did Anakin fall" }).AsTask();

    static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));
}
