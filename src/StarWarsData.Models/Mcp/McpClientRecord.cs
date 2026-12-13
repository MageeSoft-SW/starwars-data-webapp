using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Models.Mcp;

/// <summary>
/// A machine client of the MCP server (spec 049, ADR-016), stored in <c>admin.mcp_clients</c>.
/// Issued and managed by the site owner in the Admin app; read by McpServer on every request.
/// <para>
/// The key itself (<c>swd_mcp_&lt;keyId&gt;_&lt;secret&gt;</c>) is never stored: only <see cref="KeyId"/>
/// and <see cref="KeyHash"/> = base64(HMAC-SHA256(pepper, secret)).
/// </para>
/// </summary>
[BsonIgnoreExtraElements]
public class McpClientRecord
{
    /// <summary>Client id: lower-kebab, unique, chosen at creation (e.g. <c>openclaw-swdata</c>).</summary>
    [BsonId]
    public string Id { get; set; } = "";

    [BsonElement("name")]
    public string Name { get; set; } = "";

    /// <summary>Free text describing who runs the client. Never an end-user id.</summary>
    [BsonElement("owner")]
    public string Owner { get; set; } = "";

    [BsonElement("keyId")]
    public string KeyId { get; set; } = "";

    [BsonElement("keyHash")]
    public string KeyHash { get; set; } = "";

    [BsonElement("keyCreatedAt")]
    public DateTime KeyCreatedAt { get; set; }

    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    [BsonElement("revokedAt")]
    [BsonIgnoreIfNull]
    public DateTime? RevokedAt { get; set; }

    /// <summary>Granted scopes; see <c>McpScopes</c>.</summary>
    [BsonElement("scopes")]
    public List<string> Scopes { get; set; } = [];

    /// <summary>null, <c>Canon</c> or <c>Legends</c>. Applied with the ADR-013 clamp like a site filter.</summary>
    [BsonElement("defaultContinuity")]
    [BsonIgnoreIfNull]
    public string? DefaultContinuity { get; set; }

    [BsonElement("limits")]
    public McpClientLimits Limits { get; set; } = new();

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; }

    [BsonElement("updatedAt")]
    public DateTime UpdatedAt { get; set; }

    [BsonElement("lastUsedAt")]
    [BsonIgnoreIfNull]
    public DateTime? LastUsedAt { get; set; }

    public bool IsActive(DateTime utcNow) => RevokedAt is null && ExpiresAt > utcNow;
}

/// <summary>Per-client overrides. A null field means the <c>Settings.McpDefault*</c> value applies.</summary>
public class McpClientLimits
{
    [BsonElement("callsPerMinute")]
    [BsonIgnoreIfNull]
    public int? CallsPerMinute { get; set; }

    [BsonElement("callsPerDay")]
    [BsonIgnoreIfNull]
    public int? CallsPerDay { get; set; }

    [BsonElement("semanticPerDay")]
    [BsonIgnoreIfNull]
    public int? SemanticPerDay { get; set; }
}

/// <summary>
/// One MCP request reduced to metadata (spec 049), stored in <c>admin.mcp_audit</c>.
/// <para>
/// <b>Privacy contract:</b> never argument values, tool results, IP addresses or end-user ids.
/// <see cref="ClientId"/> is a service identity. Arguments are recorded as name + kind + length/count only.
/// </para>
/// </summary>
[BsonIgnoreExtraElements]
public class McpAuditRecord
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    [BsonElement("at")]
    public DateTime At { get; set; }

    /// <summary>TTL anchor.</summary>
    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    [BsonElement("clientId")]
    public string ClientId { get; set; } = "";

    /// <summary><c>internal</c> or <c>public</c>.</summary>
    [BsonElement("path")]
    public string Path { get; set; } = "";

    [BsonElement("method")]
    public string Method { get; set; } = "";

    [BsonElement("tool")]
    [BsonIgnoreIfNull]
    public string? Tool { get; set; }

    [BsonElement("args")]
    [BsonIgnoreIfNull]
    public List<McpAuditArgument>? Args { get; set; }

    [BsonElement("resultCount")]
    [BsonIgnoreIfNull]
    public int? ResultCount { get; set; }

    /// <summary>ok | error | denied_scope | rate_limited | semantic_paused | timeout | too_large</summary>
    [BsonElement("outcome")]
    public string Outcome { get; set; } = "";

    [BsonElement("errorCode")]
    [BsonIgnoreIfNull]
    public string? ErrorCode { get; set; }

    [BsonElement("durationMs")]
    public long DurationMs { get; set; }

    [BsonElement("protocolVersion")]
    [BsonIgnoreIfNull]
    public string? ProtocolVersion { get; set; }

    [BsonElement("clientName")]
    [BsonIgnoreIfNull]
    public string? ClientName { get; set; }

    [BsonElement("clientVersion")]
    [BsonIgnoreIfNull]
    public string? ClientVersion { get; set; }
}

/// <summary>Shape of one tool argument — never its value.</summary>
public class McpAuditArgument
{
    [BsonElement("name")]
    public string Name { get; set; } = "";

    /// <summary>string | number | boolean | array | object | null</summary>
    [BsonElement("kind")]
    public string Kind { get; set; } = "";

    /// <summary>String length, when <see cref="Kind"/> is string.</summary>
    [BsonElement("length")]
    [BsonIgnoreIfNull]
    public int? Length { get; set; }

    /// <summary>Element count, when <see cref="Kind"/> is array.</summary>
    [BsonElement("count")]
    [BsonIgnoreIfNull]
    public int? Count { get; set; }
}
