// Private, encrypted submitted text. Never join to chat.copilot_traces or expose to tools.
globalThis.__currentMigration = {
  id: "0027-create-chat-submissions",
  description: "Create restricted chat.submissions with per-record TTL and owner lookup",
  up(db) {
    const name = "chat.submissions";
    if (!db.getCollectionNames().includes(name)) db.createCollection(name);
    const rows = db.getCollection(name);
    rows.createIndex({ expiresAt: 1 }, { name: "expiresAt_ttl", expireAfterSeconds: 0 });
    rows.createIndex({ owner: 1, createdAt: 1 }, { name: "owner_createdAt" });
    return { collection: name, indexes: rows.getIndexes().map(i => i.name) };
  },
};
