using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Models.Mcp;
using StarWarsData.Services.Mcp;

namespace StarWarsData.McpServer;

/// <summary>What McpServer learned about one <c>/mcp</c> request before handing it to the SDK.</summary>
public sealed class McpRequestInfo
{
    public const string Internal = "internal";
    public const string Public = "public";

    /// <summary><see cref="Internal"/> (the <c>swdata-mcp</c> Docker network) or <see cref="Public"/> (through Cloudflare).</summary>
    public string Path { get; init; } = Public;

    public string ClientIp { get; init; } = "unknown";
    public string Method { get; set; } = "";
    public string? Tool { get; set; }
    public List<McpAuditArgument>? Args { get; set; }
    public string? ProtocolVersion { get; set; }
    public string? ClientName { get; set; }
    public string? ClientVersion { get; set; }

    /// <summary>Set by the request filters; null means "decide from the HTTP status".</summary>
    public string? Outcome { get; set; }

    public string? ErrorCode { get; set; }
    public int? ResultCount { get; set; }

    public static McpRequestInfo Of(HttpContext context) => context.Items[typeof(McpRequestInfo)] as McpRequestInfo ?? new McpRequestInfo();
}

/// <summary>
/// Everything McpServer checks before authentication (spec 049 contracts/http.md), plus the audit
/// row after the request:
/// <list type="number">
///   <item>Classify the path. Internal = remote address in <c>Settings.McpInternalNetworks</c> (or loopback in
///   Development) and no Cloudflare header; anything that came through the tunnel is public.</item>
///   <item>Refuse an IP that failed authentication 20 times within a minute, for 10 minutes (429).</item>
///   <item>Refuse a browser <c>Origin</c> that is not allowlisted (403) and bodies over 64 KB (413).</item>
///   <item>Public path: require a valid Cloudflare Access assertion (401).</item>
///   <item>Read the JSON-RPC method, tool name and argument <em>shapes</em> for the audit row.</item>
/// </list>
/// Refusals here do no data work: no client lookup, no tool, no OpenAI call.
/// </summary>
public sealed class McpRequestGuard(
    RequestDelegate next,
    IOptions<SettingsOptions> settings,
    IHostEnvironment environment,
    ICloudflareAccessValidator access,
    McpFailedAuthLimiter failedAuth,
    IMcpAuditSink audit,
    TimeProvider time,
    ILogger<McpRequestGuard> logger
)
{
    public const long MaxBodyBytes = 64 * 1024;
    const string CfRay = "Cf-Ray";
    const string CfConnectingIp = "Cf-Connecting-IP";
    const string CfAccessAssertion = "Cf-Access-Jwt-Assertion";

    readonly IReadOnlyList<IPNetwork> _internalNetworks = settings
        .Value.McpInternalNetworks.Select(n => IPNetwork.TryParse(n.Trim(), out var net) ? (IPNetwork?)net : null)
        .OfType<IPNetwork>()
        .ToList();

    public async Task InvokeAsync(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        var viaCloudflare = context.Request.Headers.ContainsKey(CfRay) || context.Request.Headers.ContainsKey(CfConnectingIp);
        var isInternal = !viaCloudflare && remote is not null && (IsInternalNetwork(remote) || (environment.IsDevelopment() && IPAddress.IsLoopback(remote)));
        var clientIp = viaCloudflare && context.Request.Headers[CfConnectingIp].FirstOrDefault() is { Length: > 0 } cfIp ? cfIp : remote?.ToString() ?? "unknown";
        var info = new McpRequestInfo { Path = isInternal ? McpRequestInfo.Internal : McpRequestInfo.Public, ClientIp = clientIp };
        context.Items[typeof(McpRequestInfo)] = info;

        if (failedAuth.IsBlocked(clientIp, out var retryAfter))
        {
            McpTelemetry.Denied("ip_blocked");
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return;
        }

        if (context.Request.Headers.Origin.FirstOrDefault() is { Length: > 0 } origin && !settings.Value.McpAllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            McpTelemetry.Denied("origin");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            McpTelemetry.Denied("too_large");
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = MaxBodyBytes;

        if (!isInternal && !await access.IsValidAsync(context.Request.Headers[CfAccessAssertion].FirstOrDefault(), context.RequestAborted))
        {
            McpTelemetry.Denied("cloudflare_access");
            failedAuth.RecordFailure(clientIp);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        if (HttpMethods.IsPost(context.Request.Method) && !await TryReadEnvelopeAsync(context, info))
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var started = Stopwatch.GetTimestamp();
        await next(context);

        if (context.Response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            McpTelemetry.Denied("api_key");
            failedAuth.RecordFailure(clientIp);
            return;
        }

        if (context.User.FindFirst(McpClaims.ClientId)?.Value is { } clientId && info.Method.Length > 0)
            WriteAudit(clientId, info, context.Response.StatusCode, Stopwatch.GetElapsedTime(started));
    }

    bool IsInternalNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return _internalNetworks.Any(n => n.Contains(address));
    }

    /// <summary>Buffers the (≤ 64 KB) body and records method, tool and argument shapes — never values.</summary>
    static async Task<bool> TryReadEnvelopeAsync(HttpContext context, McpRequestInfo info)
    {
        context.Request.EnableBuffering(bufferThreshold: (int)MaxBodyBytes, bufferLimit: MaxBodyBytes);
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String)
                    info.Method = Truncate(m.GetString(), 64) ?? "";
                if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object)
                    ReadParams(p, info);
            }
        }
        catch (JsonException)
        {
            // Malformed JSON is the SDK's to reject; nothing to audit.
        }
        catch (BadHttpRequestException)
        {
            return false;
        }
        finally
        {
            if (context.Request.Body.CanSeek)
                context.Request.Body.Position = 0;
        }
        info.ProtocolVersion ??= Truncate(context.Request.Headers["MCP-Protocol-Version"].FirstOrDefault(), 32);
        return true;
    }

    static void ReadParams(JsonElement p, McpRequestInfo info)
    {
        if (info.Method == "tools/call" && p.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            info.Tool = Truncate(name.GetString(), 64);
        if (info.Method == "tools/call" && p.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object)
            info.Args = args.EnumerateObject().Take(32).Select(Shape).ToList();

        // Legacy initialize carries clientInfo in params; 2026-07-28 carries it in params._meta.
        var clientInfo = p.TryGetProperty("clientInfo", out var ci) ? ci : default;
        if (p.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (clientInfo.ValueKind != JsonValueKind.Object && meta.TryGetProperty("io.modelcontextprotocol/clientInfo", out var mci))
                clientInfo = mci;
            if (meta.TryGetProperty("io.modelcontextprotocol/protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                info.ProtocolVersion = Truncate(pv.GetString(), 32);
        }
        if (p.TryGetProperty("protocolVersion", out var ipv) && ipv.ValueKind == JsonValueKind.String)
            info.ProtocolVersion ??= Truncate(ipv.GetString(), 32);
        if (clientInfo.ValueKind == JsonValueKind.Object)
        {
            info.ClientName = SafeLabel(clientInfo, "name");
            info.ClientVersion = SafeLabel(clientInfo, "version");
        }
    }

    static McpAuditArgument Shape(JsonProperty arg) =>
        arg.Value.ValueKind switch
        {
            JsonValueKind.String => new McpAuditArgument
            {
                Name = Truncate(arg.Name, 64)!,
                Kind = "string",
                Length = arg.Value.GetString()?.Length,
            },
            JsonValueKind.Number => new McpAuditArgument { Name = Truncate(arg.Name, 64)!, Kind = "number" },
            JsonValueKind.True or JsonValueKind.False => new McpAuditArgument { Name = Truncate(arg.Name, 64)!, Kind = "boolean" },
            JsonValueKind.Array => new McpAuditArgument
            {
                Name = Truncate(arg.Name, 64)!,
                Kind = "array",
                Count = arg.Value.GetArrayLength(),
            },
            JsonValueKind.Object => new McpAuditArgument { Name = Truncate(arg.Name, 64)!, Kind = "object" },
            _ => new McpAuditArgument { Name = Truncate(arg.Name, 64)!, Kind = "null" },
        };

    /// <summary>Client name/version are kept only when they look like a product label (data-model.md privacy rule).</summary>
    static string? SafeLabel(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var v)
        && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 and <= 64 } s
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ' ' or '-')
            ? s
            : null;

    static string? Truncate(string? value, int max) =>
        value is null ? null
        : value.Length <= max ? value
        : value[..max];

    void WriteAudit(string clientId, McpRequestInfo info, int status, TimeSpan elapsed)
    {
        var outcome = info.Outcome
            ?? (
                status == StatusCodes.Status429TooManyRequests ? "rate_limited"
                : status >= 400 ? "error"
                : "ok"
            );
        McpTelemetry.Call(info.Tool ?? info.Method, outcome, info.Path, elapsed);
        var now = time.GetUtcNow().UtcDateTime;
        var record = new McpAuditRecord
        {
            At = now,
            ExpiresAt = now.AddDays(Math.Max(1, settings.Value.McpAuditRetentionDays)),
            ClientId = clientId,
            Path = info.Path,
            Method = info.Method,
            Tool = info.Tool,
            Args = info.Args,
            ResultCount = info.ResultCount,
            Outcome = outcome,
            ErrorCode = info.ErrorCode,
            DurationMs = (long)elapsed.TotalMilliseconds,
            ProtocolVersion = info.ProtocolVersion,
            ClientName = info.ClientName,
            ClientVersion = info.ClientVersion,
        };
        _ = WriteAsync(record);
    }

    async Task WriteAsync(McpAuditRecord record)
    {
        try
        {
            await audit.WriteAsync(record, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write MCP audit row for {ClientId} {Method}", record.ClientId, record.Method);
        }
    }
}

/// <summary>Per-IP throttle on failed authentication: 20 failures in a minute block the IP for 10 minutes.</summary>
public sealed class McpFailedAuthLimiter(TimeProvider time)
{
    public const int MaxFailures = 20;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    static readonly TimeSpan Block = TimeSpan.FromMinutes(10);

    readonly ConcurrentDictionary<string, Entry> _entries = new();

    sealed class Entry
    {
        public DateTimeOffset WindowStart;
        public int Failures;
        public DateTimeOffset BlockedUntil;
    }

    public bool IsBlocked(string ip, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (!_entries.TryGetValue(ip, out var e))
            return false;
        lock (e)
        {
            var now = time.GetUtcNow();
            if (e.BlockedUntil <= now)
                return false;
            retryAfter = e.BlockedUntil - now;
            return true;
        }
    }

    public void RecordFailure(string ip)
    {
        var e = _entries.GetOrAdd(ip, _ => new Entry());
        lock (e)
        {
            var now = time.GetUtcNow();
            if (now - e.WindowStart > Window)
            {
                e.WindowStart = now;
                e.Failures = 0;
            }
            if (++e.Failures >= MaxFailures)
                e.BlockedUntil = now + Block;
        }
        if (_entries.Count > 10_000)
            Prune();
    }

    void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (ip, e) in _entries)
            if (e.BlockedUntil <= now && now - e.WindowStart > Window)
                _entries.TryRemove(ip, out _);
    }
}
