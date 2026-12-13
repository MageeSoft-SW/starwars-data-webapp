using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Models.Mcp;
using StarWarsData.Services.Mcp;

namespace StarWarsData.McpServer;

/// <summary>
/// In-memory usage limits for MCP clients (spec 049 data-model.md): a per-minute token bucket and a
/// per-UTC-day call budget per client, plus daily <c>semantic_search</c> caps per client and across
/// all clients (each call costs one OpenAI embedding). One McpServer replica, so in-memory is enough;
/// the global embedding count is rebuilt from <c>admin.mcp_audit</c> at startup so a restart does not
/// reopen spend (<see cref="McpGlobalCapInitializer"/>).
/// </summary>
public sealed class McpUsageLimits(IOptions<SettingsOptions> settings, TimeProvider time)
{
    readonly ConcurrentDictionary<string, ClientUsage> _clients = new();
    readonly object _globalLock = new();
    DateOnly _globalDay;
    int _globalSemantic;

    sealed class ClientUsage
    {
        public double Tokens = -1;
        public DateTimeOffset Refilled;
        public DateOnly Day;
        public int Calls;
        public int Semantic;
    }

    public enum SemanticDenial
    {
        None,
        Client,
        Global,
    }

    /// <summary>Counts one MCP request against the client's minute and day budgets.</summary>
    public bool TryAcquireCall(McpClientRecord client, out string limit, out TimeSpan retryAfter)
    {
        var perMinute = Positive(client.Limits.CallsPerMinute, settings.Value.McpDefaultCallsPerMinute);
        var perDay = Positive(client.Limits.CallsPerDay, settings.Value.McpDefaultCallsPerDay);
        var u = _clients.GetOrAdd(client.Id, _ => new ClientUsage());
        var now = time.GetUtcNow();
        lock (u)
        {
            RollDay(u, now);
            if (u.Tokens < 0)
            {
                u.Tokens = perMinute;
                u.Refilled = now;
            }
            u.Tokens = Math.Min(perMinute, u.Tokens + (now - u.Refilled).TotalMinutes * perMinute);
            u.Refilled = now;

            if (u.Calls >= perDay)
            {
                limit = "callsPerDay";
                retryAfter = NextMidnight(now) - now;
                return false;
            }
            if (u.Tokens < 1)
            {
                limit = "callsPerMinute";
                retryAfter = TimeSpan.FromMinutes((1 - u.Tokens) / perMinute);
                return false;
            }
            u.Tokens -= 1;
            u.Calls++;
            limit = "";
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>Reserves one embedding for <c>semantic_search</c>; <see cref="ReleaseSemantic"/> refunds a failed call.</summary>
    public SemanticDenial TryReserveSemantic(McpClientRecord client)
    {
        var perClient = Positive(client.Limits.SemanticPerDay, settings.Value.McpDefaultSemanticPerDay);
        var global = Math.Max(0, settings.Value.McpGlobalEmbeddingsPerDay);
        var u = _clients.GetOrAdd(client.Id, _ => new ClientUsage());
        var now = time.GetUtcNow();
        lock (u)
        {
            RollDay(u, now);
            if (u.Semantic >= perClient)
                return SemanticDenial.Client;
            lock (_globalLock)
            {
                RollGlobal(now);
                if (_globalSemantic >= global)
                    return SemanticDenial.Global;
                _globalSemantic++;
            }
            u.Semantic++;
        }
        McpTelemetry.Embedding();
        return SemanticDenial.None;
    }

    public void ReleaseSemantic(McpClientRecord client)
    {
        if (_clients.TryGetValue(client.Id, out var u))
            lock (u)
                u.Semantic = Math.Max(0, u.Semantic - 1);
        lock (_globalLock)
            _globalSemantic = Math.Max(0, _globalSemantic - 1);
    }

    /// <summary>True once today's global embedding cap is reached (shown on the Admin page).</summary>
    public bool GlobalSemanticExhausted
    {
        get
        {
            lock (_globalLock)
            {
                RollGlobal(time.GetUtcNow());
                return _globalSemantic >= settings.Value.McpGlobalEmbeddingsPerDay;
            }
        }
    }

    /// <summary>Seeds today's global embedding count (startup rebuild from the audit log).</summary>
    public void SeedGlobalSemantic(int usedToday)
    {
        lock (_globalLock)
        {
            RollGlobal(time.GetUtcNow());
            _globalSemantic = Math.Max(_globalSemantic, usedToday);
        }
    }

    public DateTimeOffset NextMidnight() => NextMidnight(time.GetUtcNow());

    static DateTimeOffset NextMidnight(DateTimeOffset now) => new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(1);

    static void RollDay(ClientUsage u, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (u.Day == today)
            return;
        u.Day = today;
        u.Calls = 0;
        u.Semantic = 0;
    }

    void RollGlobal(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (_globalDay == today)
            return;
        _globalDay = today;
        _globalSemantic = 0;
    }

    static int Positive(int? overrideValue, int fallback) => Math.Max(1, overrideValue ?? fallback);
}

/// <summary>Rebuilds today's global embedding count from <c>admin.mcp_audit</c> at startup.</summary>
public sealed class McpGlobalCapInitializer(McpUsageLimits limits, IMcpAuditSink audit, TimeProvider time, ILogger<McpGlobalCapInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var used = await audit.CountSemanticOkSinceAsync(time.GetUtcNow().UtcDateTime.Date, cancellationToken);
            limits.SeedGlobalSemantic((int)Math.Min(int.MaxValue, used));
            logger.LogInformation("MCP global embedding cap: {Used} used today before startup.", used);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not rebuild today's MCP embedding count; starting from zero.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// After authentication: counts the request against the client's minute/day budget, refusing with
/// 429 + <c>Retry-After</c> when either is spent.
/// </summary>
public sealed class McpClientRateLimitMiddleware(RequestDelegate next, McpUsageLimits limits)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items[typeof(McpClientRecord)] is McpClientRecord client && !limits.TryAcquireCall(client, out var limit, out var retryAfter))
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            McpTelemetry.RateLimited(limit);
            McpRequestInfo.Of(context).Outcome = "rate_limited";
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = seconds.ToString();
            await context.Response.WriteAsJsonAsync(
                new
                {
                    error = "rate_limited",
                    limit,
                    retryAfterSeconds = seconds,
                }
            );
            return;
        }
        await next(context);
    }
}

/// <summary>Meter <c>StarWarsData.Mcp</c> (registered in ServiceDefaults).</summary>
public static class McpTelemetry
{
    public const string MeterName = "StarWarsData.Mcp";
    static readonly Meter Meter = new(MeterName);
    static readonly Counter<long> Calls = Meter.CreateCounter<long>("starwars.mcp.calls");
    static readonly Counter<long> DeniedCounter = Meter.CreateCounter<long>("starwars.mcp.denied");
    static readonly Counter<long> RateLimitedCounter = Meter.CreateCounter<long>("starwars.mcp.ratelimited");
    static readonly Counter<long> Embeddings = Meter.CreateCounter<long>("starwars.mcp.embeddings");
    static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("starwars.mcp.duration", unit: "ms");

    public static void Call(string tool, string outcome, string path, TimeSpan elapsed)
    {
        Calls.Add(1, new("tool", tool), new("outcome", outcome), new("path", path));
        Duration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("tool", tool));
    }

    public static void Denied(string reason) => DeniedCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public static void RateLimited(string limit) => RateLimitedCounter.Add(1, new KeyValuePair<string, object?>("limit", limit));

    public static void Embedding() => Embeddings.Add(1);
}
