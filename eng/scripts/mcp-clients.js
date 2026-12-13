// MCP client keys (spec 049, ADR-016) — interim issuance until the Admin /mcp-clients page ships.
//
// Run with mongosh against the target database. The pepper MUST equal the McpServer's
// Settings__McpKeyPepper (MCP_KEY_PEPPER in the host .env), or the key will not verify.
//
//   MCP_KEY_PEPPER=... MCP_ACTION=create MCP_CLIENT_ID=openclaw-swdata \
//   MCP_SCOPES="swdata:kg.read,swdata:search.semantic" \
//     mongosh "$MONGO_URI/starwars-prod?authSource=admin" --quiet eng/scripts/mcp-clients.js
//
//   MCP_ACTION=list    → clients without key material
//   MCP_ACTION=revoke  MCP_CLIENT_ID=...   → sets revokedAt (effective within 60 s)
//   MCP_ACTION=rotate  MCP_CLIENT_ID=...   (+ MCP_KEY_PEPPER) → new key, old one stops working
//
// The key is printed ONCE (create/rotate). Put it straight into 1Password; it is not stored.
// Format and hash mirror StarWarsData.Services.Mcp.McpApiKey exactly:
//   swd_mcp_<keyId: 6 base62>_<secret: 43 base62>, keyHash = base64(HMAC-SHA256(pepper, secret)).

const crypto = require("crypto");

const ALPHABET = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
const SCOPES = ["swdata:kg.read", "swdata:search.semantic"];
const KEY_LIFETIME_DAYS = Number(process.env.MCP_KEY_LIFETIME_DAYS || 90);

function base62(length) {
  let s = "";
  for (let i = 0; i < length; i++) s += ALPHABET[crypto.randomInt(ALPHABET.length)];
  return s;
}

function newKey() {
  const pepper = process.env.MCP_KEY_PEPPER;
  if (!pepper) throw new Error("MCP_KEY_PEPPER is required (same value as the McpServer's).");
  const keyId = base62(6);
  const secret = base62(43);
  const keyHash = crypto.createHmac("sha256", Buffer.from(pepper, "utf8")).update(secret, "utf8").digest("base64");
  return { key: `swd_mcp_${keyId}_${secret}`, keyId, keyHash };
}

function requireId() {
  const id = process.env.MCP_CLIENT_ID;
  if (!id || !/^[a-z0-9]+(-[a-z0-9]+)*$/.test(id)) throw new Error("MCP_CLIENT_ID must be lower-kebab, e.g. openclaw-swdata");
  return id;
}

const clients = db.getCollection("admin.mcp_clients");
const action = process.env.MCP_ACTION || "list";
const now = new Date();
const expires = new Date(now.getTime() + KEY_LIFETIME_DAYS * 86400000);

switch (action) {
  case "create": {
    const id = requireId();
    const scopes = (process.env.MCP_SCOPES || SCOPES.join(",")).split(",").map((s) => s.trim()).filter(Boolean);
    const unknown = scopes.filter((s) => !SCOPES.includes(s));
    if (unknown.length) throw new Error(`Unknown scope(s): ${unknown.join(", ")}`);
    if (clients.findOne({ _id: id })) throw new Error(`Client ${id} exists; use rotate.`);
    const k = newKey();
    const doc = {
      _id: id,
      name: process.env.MCP_CLIENT_NAME || id,
      owner: process.env.MCP_CLIENT_OWNER || "site-owner",
      keyId: k.keyId,
      keyHash: k.keyHash,
      keyCreatedAt: now,
      expiresAt: expires,
      scopes,
      limits: {},
      createdAt: now,
      updatedAt: now,
    };
    if (process.env.MCP_DEFAULT_CONTINUITY) doc.defaultContinuity = process.env.MCP_DEFAULT_CONTINUITY;
    clients.insertOne(doc);
    print(`Created ${id} (scopes: ${scopes.join(", ")}; expires ${expires.toISOString()}).`);
    print(`KEY (shown once): ${k.key}`);
    break;
  }
  case "rotate": {
    const id = requireId();
    const k = newKey();
    const r = clients.updateOne({ _id: id }, { $set: { keyId: k.keyId, keyHash: k.keyHash, keyCreatedAt: now, expiresAt: expires, updatedAt: now }, $unset: { revokedAt: "" } });
    if (r.matchedCount !== 1) throw new Error(`No client ${id}.`);
    print(`Rotated ${id}; old key stops working within 60 s. Expires ${expires.toISOString()}.`);
    print(`KEY (shown once): ${k.key}`);
    break;
  }
  case "revoke": {
    const id = requireId();
    const r = clients.updateOne({ _id: id }, { $set: { revokedAt: now, updatedAt: now } });
    if (r.matchedCount !== 1) throw new Error(`No client ${id}.`);
    print(`Revoked ${id} (effective within 60 s).`);
    break;
  }
  case "list":
    clients
      .find({}, { keyHash: 0 })
      .sort({ _id: 1 })
      .forEach((c) => print(`${c._id}\tscopes=${c.scopes.join(",")}\texpires=${c.expiresAt.toISOString()}\trevoked=${c.revokedAt ? c.revokedAt.toISOString() : "-"}\tlastUsed=${c.lastUsedAt ? c.lastUsedAt.toISOString() : "-"}`));
    break;
  default:
    throw new Error(`Unknown MCP_ACTION ${action} (create | rotate | revoke | list).`);
}
