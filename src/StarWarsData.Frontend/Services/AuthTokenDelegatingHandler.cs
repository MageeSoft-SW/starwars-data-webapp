using System.Security.Claims;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// DelegatingHandler for every ApiService request. It sends the internal service token
/// (<c>X-Internal-Token</c>, ADR-017), which ApiService requires on every request, and the
/// signed-in user's identity (<c>X-User-Id</c> / <c>X-User-Roles</c>), which ApiService trusts
/// only alongside that token.
///
/// Uses IHttpContextAccessor which works via AsyncLocal — the HttpContext from the
/// initial prerender request remains accessible throughout the Blazor circuit.
/// </summary>
public class UserIdDelegatingHandler(IHttpContextAccessor httpContextAccessor, IConfiguration configuration) : DelegatingHandler
{
    public const string InternalTokenHeader = "X-Internal-Token";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var internalToken = configuration["Settings:InternalApiToken"];
        if (!string.IsNullOrEmpty(internalToken))
        {
            request.Headers.Remove(InternalTokenHeader);
            request.Headers.TryAddWithoutValidation(InternalTokenHeader, internalToken);
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated == true)
        {
            var userId = httpContext.User.FindFirst("sub")?.Value ?? httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!string.IsNullOrEmpty(userId))
            {
                request.Headers.Remove("X-User-Id");
                request.Headers.Add("X-User-Id", userId);

                var roles = httpContext.User.FindAll("roles").Select(c => c.Value).Distinct();
                var rolesHeader = string.Join(",", roles);
                if (!string.IsNullOrEmpty(rolesHeader))
                {
                    request.Headers.Remove("X-User-Roles");
                    request.Headers.Add("X-User-Roles", rolesHeader);
                }
            }
        }

        return base.SendAsync(request, cancellationToken);
    }
}
