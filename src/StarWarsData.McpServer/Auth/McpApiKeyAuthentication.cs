using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Models.Mcp;
using StarWarsData.Services.Mcp;

namespace StarWarsData.McpServer;

/// <summary>Claims McpServer puts on an authenticated MCP client.</summary>
public static class McpClaims
{
    public const string ClientId = "client_id";
    public const string Scope = "scope";
    public const string DefaultContinuity = "default_continuity";
    public const string Path = "mcp_path";
}

/// <summary>
/// <c>Authorization: Bearer swd_mcp_&lt;keyId&gt;_&lt;secret&gt;</c> (spec 049, ADR-016). Looks the key id up in
/// <c>admin.mcp_clients</c> (cached), checks HMAC-SHA256(pepper, secret) in fixed time, and refuses
/// revoked or expired clients. Failures carry no reason — a caller cannot tell an unknown key from a
/// revoked one.
/// </summary>
public sealed class McpApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IMcpClientStore clients,
    McpKeyPepper pepper,
    TimeProvider time
) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        if (!McpApiKey.TryParse(header["Bearer ".Length..].Trim(), out var keyId, out var secret))
            return AuthenticateResult.Fail("invalid key");

        var client = await clients.FindByKeyIdAsync(keyId, Context.RequestAborted);
        if (client is null || !McpApiKey.Verify(pepper.Value, secret, client.KeyHash) || !client.IsActive(time.GetUtcNow().UtcDateTime))
            return AuthenticateResult.Fail("invalid key");

        clients.Touch(client.Id);

        var claims = new List<Claim> { new(McpClaims.ClientId, client.Id), new(McpClaims.Path, McpRequestInfo.Of(Context).Path) };
        claims.AddRange(client.Scopes.Where(McpScopes.All.Contains).Select(s => new Claim(McpClaims.Scope, s)));
        if (!string.IsNullOrEmpty(client.DefaultContinuity))
            claims.Add(new Claim(McpClaims.DefaultContinuity, client.DefaultContinuity));
        Context.Items[typeof(McpClientRecord)] = client;

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName, McpClaims.ClientId, null));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

/// <summary>
/// The server-side pepper for MCP key hashes (<c>Settings.McpKeyPepper</c>), shared by Admin and
/// McpServer. Required outside Development; Development falls back to a fixed local value so a
/// fresh clone works without secrets (keys issued locally never work against a deployed server).
/// </summary>
public sealed class McpKeyPepper
{
    public const string DevelopmentFallback = "swdata-local-development-pepper";

    public McpKeyPepper(IOptions<SettingsOptions> settings, IHostEnvironment environment)
    {
        var configured = settings.Value.McpKeyPepper;
        if (string.IsNullOrEmpty(configured) && !environment.IsDevelopment())
            throw new InvalidOperationException("Settings:McpKeyPepper is not configured. McpServer requires it outside Development (spec 049); set MCP_KEY_PEPPER in the host .env.");
        Value = string.IsNullOrEmpty(configured) ? DevelopmentFallback : configured;
    }

    public string Value { get; }
}
