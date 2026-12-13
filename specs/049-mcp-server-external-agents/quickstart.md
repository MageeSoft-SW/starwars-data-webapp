# Quickstart: MCP server for external agents

**Spec**: [spec.md](spec.md)

This describes the target behaviour once the build is done. The operator guide, `eng/docs/mcp-server.md`, is written in the build phase from this file.

## 1. Run locally

```bash
dotnet run --project src/StarWarsData.AppHost
# or, from an agent: aspire run --isolated --detach   (eng/docs/aspire-isolated-mode-for-claude-code.md)
```

- The `mcpserver` resource appears in the Aspire dashboard. Its endpoint is `http://localhost:<port>/mcp`.
- In Development:
  - no secrets are needed: the internal token check is off and the key pepper falls back to a fixed local value;
  - the loopback address counts as `internal`, so no Cloudflare Access JWT is needed.

## 2. Issue a key

**Now (interim):** run [eng/scripts/mcp-clients.js](../../eng/scripts/mcp-clients.js) with mongosh. The pepper must equal the server's (locally, in Development: `swdata-local-development-pepper`).

```bash
MCP_KEY_PEPPER=... MCP_ACTION=create MCP_CLIENT_ID=openclaw-swdata \
  mongosh "$MONGO_URI/starwars-dev?authSource=admin" --quiet eng/scripts/mcp-clients.js
```

The script also supports `rotate`, `revoke` and `list`; see [eng/docs/mcp-server.md](../../eng/docs/mcp-server.md).

**Later (T033), from the Admin app:**

1. Open the Admin app, then `/mcp-clients`, then **New client**.
2. Fill in:
   - id: `openclaw-swdata`
   - scopes: `swdata:kg.read`, `swdata:search.semantic`
   - default continuity: none
3. Copy the key (`swd_mcp_…`) now. It is shown once.

**Either way,** store the key in 1Password as `swdata / MCP key — openclaw-swdata`.

## 3. Smoke-test with the C# SDK client

```csharp
var transport = new HttpClientTransport(new()
{
    Endpoint = new Uri("http://localhost:<port>/mcp"),
    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {key}" },
});
await using var client = await McpClient.CreateAsync(transport);
var tools = await client.ListToolsAsync();                  // 11 tools (10 without the semantic scope)
var r = await client.CallToolAsync("search_entities", new Dictionary<string, object?> { ["names"] = new[] { "Count Dooku" } });
```

The MCP Inspector also works: Streamable HTTP, URL `…/mcp`, header `Authorization: Bearer …`.

**Expected refusals:**

- no key → 401;
- a revoked key → 401 after at most 60 s;
- a kg-only key calling `semantic_search` → JSON-RPC error `insufficient_scope`.

## 4. Connect OpenClaw on Tower (the later unraid phase)

**Network.** Create it once on Tower:

```bash
docker network create swdata-mcp
```

- The generated swdata compose attaches `mcpserver` to it as an external network.
- The OpenClaw compose attaches the gateway to it as well.
- `mcpserver` publishes no host port.

**Secret.** The OpenClaw compose env gets `SWDATA_MCP_TOKEN`, resolved from 1Password Connect. It is never committed.

**`apps/OpenClaw/openclaw.json`** (sketch):

```jsonc
{
  "mcp": {
    "servers": {
      "swdata": {
        "url": "http://mcpserver:<MCPSERVER_PORT>/mcp",   // MCPSERVER_PORT from the swdata host .env
        "transport": "streamable-http",
        "headers": { "Authorization": "Bearer ${SWDATA_MCP_TOKEN}" },
        "toolFilter": {
          "include": [
            "search_entities", "get_entity_details", "get_relationships",
            "find_entities_by_year", "get_galaxy_year", "semantic_search", "keyword_search",
            "count_entities", "top_connected_entities", "count_by_year_range", "describe_schema"
          ]
        }
      }
    }
  },
  "agents": {
    "entries": {
      "swdata": {
        // allow only the swdata MCP tools; no shell, no web, no fs.
        // Exact prefix form (e.g. "swdata__*") to be verified against OpenClaw docs (spec Q2).
      }
    }
  }
}
```

**An off-Tower client** uses `https://swdata.ai/mcp` and adds these headers beside `Authorization`:

```jsonc
"headers": {
  "Authorization": "Bearer ${SWDATA_MCP_TOKEN}",
  "CF-Access-Client-Id": "${CF_ACCESS_CLIENT_ID}",
  "CF-Access-Client-Secret": "${CF_ACCESS_CLIENT_SECRET}"
}
```

## 5. Cloudflare setup (deploy phase)

1. **Tunnel ingress.** Put this rule **before** the `swdata.ai` frontend rule:

   ```yaml
   - hostname: swdata.ai
     path: ^/mcp
     service: http://mcpserver:<MCPSERVER_PORT>
   ```

   The fallback is a dedicated hostname, `mcp.swdata.ai`.
2. **Zero Trust Access.** Create a self-hosted application for `swdata.ai/mcp`, with one policy: Action **Service Auth**, Include **Service Token** = `swdata-mcp-<client>`.
3. **McpServer settings.** Copy the application's **AUD tag** into `Settings__McpCloudflareAccessAud` and the team domain into `Settings__McpCloudflareAccessTeamDomain`.

## 6. Smoke set for SC-001

Ask OpenClaw's `swdata` agent these questions. Every answer must come only from swdata MCP tool calls.

1. Who trained Count Dooku, and who did Dooku train?
2. What happened in 19 BBY? Name five events.
3. Which planets did the Galactic Empire control in 0 ABY?
4. How many Jedi Masters are there in Canon?
5. Which characters are most connected to the Battle of Yavin?
6. Why did Anakin Skywalker turn to the dark side? Cite the article sections.
7. What is the homeworld of Thrawn in Legends?
8. Compare the number of battles per decade from 30 BBY to 10 ABY.
9. What relationship labels connect a Character to an Organization?
10. Find the article text containing "I have the high ground".
