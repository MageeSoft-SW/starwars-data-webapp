using System.Security.Claims;
using StarWarsData.Models;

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

        request.Headers.Remove("X-User-Id");
        request.Headers.Remove("X-User-Roles");
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated == true)
        {
            var userId = httpContext.User.FindFirst("sub")?.Value ?? httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!string.IsNullOrEmpty(userId))
            {
                request.Headers.Add("X-User-Id", userId);

                var roles = httpContext.User.FindAll("roles").Select(c => c.Value).Distinct();
                var rolesHeader = string.Join(",", roles);
                if (!string.IsNullOrEmpty(rolesHeader))
                {
                    request.Headers.Add("X-User-Roles", rolesHeader);
                }
            }
        }

        // Only our server-side client supplies this proof, never a browser request header.
        request.Headers.Remove(ChatSubmission.GuestHeader);
        if (
            httpContext?.User.Identity?.IsAuthenticated != true
            && request.RequestUri?.AbsolutePath is "/kernel/stream" or "/copilot/stream" or "/api/chat/submissions"
            && GuestChatCookie.Proof(httpContext) is { } proof
        )
            request.Headers.Add(ChatSubmission.GuestHeader, proof);

        return base.SendAsync(request, cancellationToken);
    }
}
