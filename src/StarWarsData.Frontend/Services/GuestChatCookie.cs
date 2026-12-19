using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.JSInterop;
using StarWarsData.Models;

namespace StarWarsData.Frontend.Services;

public sealed record SubmissionNoticeSettings(bool Enabled);

/// <summary>Bridge the live Blazor circuit and a same-origin browser POST without exposing the cookie or proof to JS.</summary>
public sealed class GuestChatCookie(bool auditEnabled)
{
    public const string Name = "__Host-sw-chat";
    const string Unavailable = "Couldn’t verify this browser. Allow cookies for this site and try again, or sign in.";

    sealed class CheckState(bool forSend)
    {
        public bool ForSend { get; } = forSend;
        public string? ExpectedProof;
        public volatile string? VerifiedProof;
    }

    // A check exists only during one JS interop call. Its random ID is unrelated to the
    // owner and cannot be used to retrieve the proof or access the submissions API.
    readonly ConcurrentDictionary<Guid, CheckState> pending = new();

    public async Task<string?> PrepareAsync(IJSRuntime js, HttpClient client, bool authenticated, bool forSend)
    {
        client.DefaultRequestHeaders.Remove(ChatSubmission.GuestHeader);
        if (authenticated || (forSend && !auditEnabled))
            return null;

        var id = Guid.NewGuid();
        var check = new CheckState(forSend);
        pending[id] = check;
        try
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", "./js/submissions.js");
            await module.InvokeVoidAsync("checkGuestCookie", id);
            if (check.VerifiedProof is not { } proof)
                return forSend ? Unavailable : "No guest cookie found. Use the browser profile where you sent the messages and allow cookies for this site.";

            client.DefaultRequestHeaders.Add(ChatSubmission.GuestHeader, proof);
            return null;
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException)
        {
            return Unavailable;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public IResult Check(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (context.User.Identity?.IsAuthenticated == true || !Guid.TryParse(context.Request.Headers["X-Chat-Check"], out var id) || !pending.TryGetValue(id, out var check))
            return Results.BadRequest();

        lock (check)
        {
            if (check.VerifiedProof is not null)
                return Results.BadRequest();

            var token = context.Request.Cookies[Name] is { Length: 64 } value && value.All(char.IsAsciiHexDigit) ? Convert.FromHexString(value) : null;
            var proof = token is null ? null : Digest(token);
            if (check.ExpectedProof is not null)
            {
                if (proof != check.ExpectedProof)
                    return Results.Conflict();
            }
            else if (check.ForSend && auditEnabled)
            {
                // Refresh only on guest sends so ownership outlives the last retained turn.
                token ??= RandomNumberGenerator.GetBytes(32);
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
                if (proof is null)
                {
                    check.ExpectedProof = Digest(token);
                    return Results.Accepted();
                }
            }

            if (proof is null)
                return Results.Conflict();
            check.VerifiedProof = proof;
            return Results.NoContent();
        }
    }

    static string Digest(byte[] token) => Convert.ToHexStringLower(SHA256.HashData(token));
}
