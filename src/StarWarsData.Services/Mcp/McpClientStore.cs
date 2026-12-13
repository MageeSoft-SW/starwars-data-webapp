using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Mcp;

namespace StarWarsData.Services.Mcp;

/// <summary>Read side of <c>admin.mcp_clients</c> used by McpServer on every request.</summary>
public interface IMcpClientStore
{
    /// <summary>The client owning <paramref name="keyId"/>, or null. Cached briefly, so revocation applies within <see cref="McpClientStore.CacheTtl"/>.</summary>
    Task<McpClientRecord?> FindByKeyIdAsync(string keyId, CancellationToken ct);

    /// <summary>Records use; written at most once a minute per client. Best effort.</summary>
    void Touch(string clientId);
}

/// <summary>
/// Mongo-backed <see cref="IMcpClientStore"/>. Hits are cached for 60 s and misses for 10 s,
/// which bounds both revocation latency and the database load an invalid-key flood can cause
/// (the pre-auth IP limiter bounds that further).
/// </summary>
public sealed class McpClientStore(IMongoClient mongoClient, IOptions<SettingsOptions> settings, IMemoryCache cache, TimeProvider time, ILogger<McpClientStore> logger) : IMcpClientStore
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(10);
    static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    readonly IMongoCollection<McpClientRecord> _clients = mongoClient.GetDatabase(settings.Value.DatabaseName).GetCollection<McpClientRecord>(Collections.McpClients);
    readonly ConcurrentDictionary<string, DateTime> _lastTouch = new();

    public async Task<McpClientRecord?> FindByKeyIdAsync(string keyId, CancellationToken ct)
    {
        var cacheKey = "mcp-client:" + keyId;
        if (cache.TryGetValue(cacheKey, out McpClientRecord? cached))
            return cached;

        var record = await _clients.Find(c => c.KeyId == keyId).FirstOrDefaultAsync(ct);
        cache.Set(cacheKey, record, record is null ? MissTtl : CacheTtl);
        return record;
    }

    public void Touch(string clientId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (_lastTouch.TryGetValue(clientId, out var last) && now - last < TouchInterval)
            return;
        _lastTouch[clientId] = now;
        _ = TouchAsync(clientId, now);
    }

    async Task TouchAsync(string clientId, DateTime now)
    {
        try
        {
            await _clients.UpdateOneAsync(c => c.Id == clientId, Builders<McpClientRecord>.Update.Set(c => c.LastUsedAt, now));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record lastUsedAt for MCP client {ClientId}", clientId);
        }
    }
}

/// <summary>Write side of <c>admin.mcp_audit</c> plus the one read McpServer needs at startup.</summary>
public interface IMcpAuditSink
{
    Task WriteAsync(McpAuditRecord record, CancellationToken ct);

    /// <summary>Successful <c>semantic_search</c> calls since <paramref name="sinceUtc"/> — rebuilds the global embedding cap after a restart.</summary>
    Task<long> CountSemanticOkSinceAsync(DateTime sinceUtc, CancellationToken ct);
}

public sealed class MongoMcpAuditSink(IMongoClient mongoClient, IOptions<SettingsOptions> settings) : IMcpAuditSink
{
    readonly IMongoCollection<McpAuditRecord> _audit = mongoClient.GetDatabase(settings.Value.DatabaseName).GetCollection<McpAuditRecord>(Collections.McpAudit);

    public Task WriteAsync(McpAuditRecord record, CancellationToken ct) => _audit.InsertOneAsync(record, cancellationToken: ct);

    public Task<long> CountSemanticOkSinceAsync(DateTime sinceUtc, CancellationToken ct) =>
        _audit.CountDocumentsAsync(a => a.Tool == ToolNames.GraphRAG.SemanticSearch && a.Outcome == "ok" && a.At >= sinceUtc, cancellationToken: ct);
}
