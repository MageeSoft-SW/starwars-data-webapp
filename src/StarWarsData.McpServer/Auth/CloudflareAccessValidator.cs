using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using StarWarsData.Models;

namespace StarWarsData.McpServer;

/// <summary>Checks the Cloudflare Access assertion a request carries on the public route (spec 049).</summary>
public interface ICloudflareAccessValidator
{
    Task<bool> IsValidAsync(string? assertion, CancellationToken ct);
}

/// <summary>
/// Validates <c>Cf-Access-Jwt-Assertion</c>: RS256 signature against the team's JWKS
/// (<c>https://&lt;team&gt;/cdn-cgi/access/certs</c>, cached for an hour, refreshed early on an
/// unknown key id at most once a minute), issuer <c>https://&lt;team&gt;</c>, audience = the Access
/// application's AUD tag, and lifetime. Fails closed when the team or AUD is not configured.
/// </summary>
public sealed class CloudflareAccessValidator(IHttpClientFactory httpClientFactory, IOptions<SettingsOptions> settings, TimeProvider time, ILogger<CloudflareAccessValidator> logger)
    : ICloudflareAccessValidator
{
    public const string HttpClientName = "cloudflare-access";
    static readonly TimeSpan KeysTtl = TimeSpan.FromHours(1);
    static readonly TimeSpan MinRefresh = TimeSpan.FromMinutes(1);

    readonly JsonWebTokenHandler _handler = new();
    readonly SemaphoreSlim _refresh = new(1, 1);
    IList<SecurityKey> _keys = [];
    DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;

    public async Task<bool> IsValidAsync(string? assertion, CancellationToken ct)
    {
        var team = settings.Value.McpCloudflareAccessTeamDomain.Trim().TrimEnd('/');
        var aud = settings.Value.McpCloudflareAccessAud.Trim();
        if (string.IsNullOrEmpty(assertion) || string.IsNullOrEmpty(team) || string.IsNullOrEmpty(aud))
            return false;
        if (!team.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            team = "https://" + team;

        var result = await ValidateAsync(assertion, team, aud, forceRefresh: false, ct);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
            result = await ValidateAsync(assertion, team, aud, forceRefresh: true, ct);
        return result.IsValid;
    }

    async Task<TokenValidationResult> ValidateAsync(string assertion, string team, string aud, bool forceRefresh, CancellationToken ct)
    {
        var keys = await GetKeysAsync(team, forceRefresh, ct);
        return await _handler.ValidateTokenAsync(
            assertion,
            new TokenValidationParameters
            {
                ValidIssuer = team,
                ValidAudience = aud,
                IssuerSigningKeys = keys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
            }
        );
    }

    async Task<IList<SecurityKey>> GetKeysAsync(string team, bool forceRefresh, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var age = now - _fetchedAt;
        if (age < KeysTtl && !(forceRefresh && age > MinRefresh))
            return _keys;

        await _refresh.WaitAsync(ct);
        try
        {
            age = time.GetUtcNow() - _fetchedAt;
            if (age < KeysTtl && !(forceRefresh && age > MinRefresh))
                return _keys;
            var json = await httpClientFactory.CreateClient(HttpClientName).GetStringAsync($"{team}/cdn-cgi/access/certs", ct);
            _keys = new JsonWebKeySet(json).GetSigningKeys();
            _fetchedAt = time.GetUtcNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not fetch Cloudflare Access signing keys; keeping {Count} cached key(s).", _keys.Count);
        }
        finally
        {
            _refresh.Release();
        }
        return _keys;
    }
}
