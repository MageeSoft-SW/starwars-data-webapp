// Migration 0026: Create admin.mcp_clients and admin.mcp_audit (spec 049, ADR-016)
//
// admin.mcp_clients — one row per machine client of the MCP server (/mcp). Written by the Admin
// app, read by McpServer. Holds the key id and an HMAC-SHA256 of the key secret (server-side
// pepper), never the key itself. Shape: McpClientRecord in StarWarsData.Services/Mcp.
//
// admin.mcp_audit — one METADATA-only row per authenticated MCP request: client id, method,
// tool, argument names + value shapes, result count, outcome, duration. Never argument values,
// results, IPs or end-user ids (same rule as chat.copilot_traces). Retention: TTL on `expiresAt`
// (each row carries its own expiry = at + Settings.McpAuditRetentionDays, default 90).
//
// Idempotent: createCollection is skipped when the collection exists and createIndex is a
// no-op for an identical definition.

globalThis.__currentMigration = {
  id: "0026-create-mcp-clients-and-audit",
  description: "Create admin.mcp_clients (MCP keys, hashed) and admin.mcp_audit (metadata-only, TTL)",

  up(db) {
    const existing = db.getCollectionNames();
    for (const name of ["admin.mcp_clients", "admin.mcp_audit"]) {
      if (!existing.includes(name)) {
        db.createCollection(name);
        print(`    Created collection ${name}.`);
      } else {
        print(`    Collection ${name} already exists.`);
      }
    }

    const clients = db.getCollection("admin.mcp_clients");
    print("    Creating unique index on admin.mcp_clients.keyId...");
    clients.createIndex({ keyId: 1 }, { name: "keyId_1", unique: true });
    clients.createIndex({ revokedAt: 1, expiresAt: 1 }, { name: "revokedAt_1_expiresAt_1" });

    const audit = db.getCollection("admin.mcp_audit");
    print("    Creating TTL + query indexes on admin.mcp_audit...");
    audit.createIndex({ expiresAt: 1 }, { name: "expiresAt_ttl", expireAfterSeconds: 0 });
    audit.createIndex({ clientId: 1, at: -1 }, { name: "clientId_1_at_-1" });
    // Also serves the startup rebuild of the global embedding cap
    // (tool: "semantic_search", outcome: "ok", at >= today 00:00 UTC).
    audit.createIndex({ tool: 1, outcome: 1, at: -1 }, { name: "tool_1_outcome_1_at_-1" });

    return {
      clients: clients.getIndexes().map((i) => i.name),
      audit: audit.getIndexes().map((i) => i.name),
    };
  },
};
