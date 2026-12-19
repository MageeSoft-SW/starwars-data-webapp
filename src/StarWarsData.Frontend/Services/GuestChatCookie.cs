using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace StarWarsData.Frontend.Services;

public sealed record SubmissionNoticeSettings(bool Enabled);

/// <summary>Ownership of guest submissions follows this browser, never its IP, account or chat history.</summary>
public static class GuestChatCookie
{
    public const string Name = "__Host-sw-chat";

    public static async Task IssueAsync(HttpContext context, RequestDelegate next)
    {
        // Refresh on document loads before the interactive circuit connects. Restrict to
        // top-level HTML, so simultaneous asset requests cannot replace a new visitor's key.
        if (
            context.User.Identity?.IsAuthenticated != true
            && HttpMethods.IsGet(context.Request.Method)
            && context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
        )
        {
            var token = Read(context) ?? RandomNumberGenerator.GetBytes(32);
            context.Response.Cookies.Append(
                Name,
                Convert.ToHexStringLower(token),
                new CookieOptions
                {
                    Path = "/",
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.Lax,
                    IsEssential = true,
                    MaxAge = TimeSpan.FromDays(31),
                }
            );
            context.Response.Headers.CacheControl = "private, no-store";
        }
        await next(context);
    }

    static byte[]? Read(HttpContext? context) => context?.Request.Cookies[Name] is { Length: 64 } value && value.All(char.IsAsciiHexDigit) ? Convert.FromHexString(value) : null;

    public static string? Proof(HttpContext? context) => Read(context) is { } token ? Convert.ToHexStringLower(SHA256.HashData(token)) : null;
}
