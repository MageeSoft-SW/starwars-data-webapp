// Private, encrypted submitted text. Never join to chat.copilot_traces or expose to tools.
globalThis.__currentMigration = {
  id: "0027-create-chat-submissions",
  description: "Create restricted chat.submissions with per-record TTL and owner lookup",
  up(db) {
    const name = "chat.submissions";
    if (!db.getCollectionNames().includes(name)) {
      try {
        db.createCollection(name);
      } catch (error) {
        // A concurrent first insert can create the collection before this call.
        if (error.code !== 48 && error.codeName !== "NamespaceExists") throw error;
      }
    }
    const rows = db.getCollection(name);
    rows.createIndex({ expiresAt: 1 }, { name: "expiresAt_ttl", expireAfterSeconds: 0 });
    rows.createIndex({ owner: 1, createdAt: 1 }, { name: "owner_createdAt" });
    return { collection: name, indexes: rows.getIndexes().map(i => i.name) };
  },
};
