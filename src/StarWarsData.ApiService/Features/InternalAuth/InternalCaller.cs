using System.Security.Cryptography;
using System.Text;
using StarWarsData.Models;

namespace StarWarsData.ApiService.Features.InternalAuth;

/// <summary>
/// Who is calling ApiService, as asserted by the trusted Frontend (ADR-017). Read only after
/// <see cref="InternalCallerMiddleware"/> has accepted the request's <c>X-Internal-Token</c>, so
/// the identity headers are known to come from a caller holding the service token.
/// </summary>
public interface IInternalCaller
{
    /// <summary>Keycloak <c>sub</c> of the signed-in user, or null for an anonymous visitor.</summary>
    string? UserId { get; }

    /// <summary>Realm roles of the signed-in user (empty when anonymous).</summary>
    IReadOnlyList<string> Roles { get; }

    /// <summary>Digest of the random HttpOnly browser capability. Never used for authenticated callers.</summary>
    string? GuestProof { get; }

    bool IsAuthenticated { get; }

    bool IsAdmin { get; }

    /// <summary>Best-effort client IP for anonymous rate-limit partitioning (first <c>X-Forwarded-For</c> hop, else the socket).</summary>
    string ClientIp { get; }
}

/// <summary>Request-scoped <see cref="IInternalCaller"/> over the current request's headers.</summary>
public sealed class InternalCaller(IHttpContextAccessor accessor) : IInternalCaller
{
    public const string UserIdHeader = "X-User-Id";
    public const string RolesHeader = "X-User-Roles";

    HttpContext Context => accessor.HttpContext ?? throw new InvalidOperationException("IInternalCaller used outside a request.");

    public string? UserId => FromRequest(Context.Request).UserId;

    public string? GuestProof => !IsAuthenticated && Context.Request.Headers[ChatSubmission.GuestHeader].ToString() is { Length: 64 } proof && proof.All(char.IsAsciiHexDigit) ? proof : null;

    public IReadOnlyList<string> Roles => FromRequest(Context.Request).Roles;

    public bool IsAuthenticated => UserId is not null;

    public bool IsAdmin => Roles.Contains("admin", StringComparer.OrdinalIgnoreCase);

    public string ClientIp =>
        Context.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim() is { Length: > 0 } forwarded ? forwarded : Context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>Parses the identity headers. Empty values count as absent.</summary>
    public static (string? UserId, IReadOnlyList<string> Roles) FromRequest(HttpRequest request)
    {
        var userId = request.Headers[UserIdHeader].FirstOrDefault();
        var roles = (request.Headers[RolesHeader].FirstOrDefault() ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return (string.IsNullOrEmpty(userId) ? null : userId, roles);
    }
}

/// <summary>
/// First gate of ApiService (ADR-017): every request must carry the internal service token in
/// <c>X-Internal-Token</c>, otherwise 401 with an empty body and nothing downstream runs. The
/// Development health endpoints are exempt. An empty configured token is only allowed in
/// Development (see <see cref="InternalApiToken.EnsureConfigured"/>), where the check is skipped.
/// </summary>
public sealed class InternalCallerMiddleware(RequestDelegate next, InternalApiToken token)
{
    public const string TokenHeader = "X-Internal-Token";

    static readonly PathString[] Exempt = ["/health", "/alive"];

    public Task InvokeAsync(HttpContext context)
    {
        if (!token.IsConfigured || Exempt.Any(p => context.Request.Path.StartsWithSegments(p)) || token.Matches(context.Request.Headers[TokenHeader].FirstOrDefault()))
            return next(context);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }
}

/// <summary>The configured internal service token, compared in fixed time.</summary>
public sealed class InternalApiToken
{
    readonly byte[] _expected;

    public InternalApiToken(string? configured) => _expected = Encoding.UTF8.GetBytes(configured ?? "");

    public bool IsConfigured => _expected.Length > 0;

    public bool Matches(string? presented)
    {
        if (!IsConfigured || string.IsNullOrEmpty(presented))
            return false;
        return CryptographicOperations.FixedTimeEquals(_expected, Encoding.UTF8.GetBytes(presented));
    }

    /// <summary>
    /// Fails startup outside Development when no token is configured, so a production ApiService
    /// can never run with the check silently disabled.
    /// </summary>
    public static void EnsureConfigured(IHostEnvironment environment, string? configured)
    {
        if (string.IsNullOrEmpty(configured) && !environment.IsDevelopment())
            throw new InvalidOperationException(
                "Settings:InternalApiToken is not configured. ApiService requires the internal service token outside Development (ADR-017); "
                    + "set the AppHost 'internal-api-token' parameter / INTERNAL_API_TOKEN in the host .env."
            );
    }
}
