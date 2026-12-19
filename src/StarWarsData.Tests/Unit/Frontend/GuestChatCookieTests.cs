using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.JSInterop;
using StarWarsData.Frontend.Services;
using StarWarsData.Models;

namespace StarWarsData.Tests.Unit.Frontend;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class GuestChatCookieTests
{
    static DefaultHttpContext Post(GuestChatCookie service, Guid id, int expectedStatus, string? cookie = null, bool authenticated = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Headers["X-Chat-Check"] = id.ToString();
        context.Request.Headers[ChatSubmission.GuestHeader] = new string('a', 64); // untrusted
        if (cookie is not null)
            context.Request.Headers.Cookie = $"{GuestChatCookie.Name}={cookie}";
        if (authenticated)
            context.User = new ClaimsPrincipal(new ClaimsIdentity("account"));

        var result = service.Check(context);
        Assert.AreEqual(expectedStatus, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.IsTrue(context.Response.GetTypedHeaders().CacheControl?.NoStore);
        if (expectedStatus >= 400)
            Assert.IsEmpty(context.Response.Headers.SetCookie);
        return context;
    }

    [TestMethod]
    public async Task FirstSend_RequiresCookieRoundTrip_ThenRenewsSameOwnerOnLaterSend()
    {
        var service = new GuestChatCookie(true);
        using var client = new HttpClient();
        string? cookie = null;
        Guid used = default;
        var browser = new Browser(id =>
        {
            used = id;
            var response = Post(service, id, 202, "bad");
            var header = response.Response.GetTypedHeaders().SetCookie.Single();
            Assert.AreEqual(GuestChatCookie.Name, header.Name.Value);
            Assert.IsTrue(header.HttpOnly && header.Secure);
            Assert.IsFalse(header.Domain.HasValue);
            Assert.AreEqual("/", header.Path.Value);
            Assert.AreEqual(TimeSpan.FromDays(31), header.MaxAge);
            Assert.AreEqual(64, header.Value.Length);
            cookie = header.Value.Value;
            Assert.IsEmpty(Post(service, id, 204, cookie).Response.Headers.SetCookie);
        });
        Assert.IsNull(await service.PrepareAsync(browser, client, authenticated: false, forSend: true));
        Post(service, used, 400, cookie);
        var proof = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(cookie!)));
        Assert.AreEqual(proof, client.DefaultRequestHeaders.GetValues(ChatSubmission.GuestHeader).Single());

        var returning = new Browser(id => Assert.AreEqual(cookie, Post(service, id, 204, cookie).Response.GetTypedHeaders().SetCookie.Single().Value.Value));
        Assert.IsNull(await service.PrepareAsync(returning, client, authenticated: false, forSend: true));
        Assert.AreEqual(proof, client.DefaultRequestHeaders.GetValues(ChatSubmission.GuestHeader).Single());
    }

    [TestMethod]
    public async Task BlockedOrReplacedCookie_CannotSend_EvenWhenJsReportsSuccess()
    {
        var service = new GuestChatCookie(true);
        foreach (var returned in new[] { null, "bad", new string('b', 64) })
        {
            using var client = new HttpClient();
            var browser = new Browser(id =>
            {
                Post(service, id, 202);
                Post(service, id, 409, returned);
            });
            var error = await service.PrepareAsync(browser, client, authenticated: false, forSend: true);
            Assert.IsNotNull(error);
            Assert.Contains("Allow cookies", error);
            Assert.Contains("sign in", error);
            Assert.IsFalse(client.DefaultRequestHeaders.Contains(ChatSubmission.GuestHeader));
        }
    }

    [TestMethod]
    public async Task AccountsAndDisabledSends_SkipCookieAndProof_UnsolicitedChecksCannotIssue()
    {
        var browser = new Browser(_ => Assert.Fail("Unexpected browser request"));
        using var client = new HttpClient();
        foreach (var (enabled, authenticated) in new[] { (true, true), (false, false), (false, true) })
        {
            var service = new GuestChatCookie(enabled);
            client.DefaultRequestHeaders.Add(ChatSubmission.GuestHeader, "stale");
            Assert.IsNull(await service.PrepareAsync(browser, client, authenticated, forSend: true));
            Assert.IsFalse(client.DefaultRequestHeaders.Contains(ChatSubmission.GuestHeader));
            Post(service, Guid.NewGuid(), 400);
        }
        var active = new GuestChatCookie(true);
        var changed = new Browser(id => Post(active, id, 400, authenticated: true));
        Assert.IsNotNull(await active.PrepareAsync(changed, client, authenticated: false, forSend: true));
        Assert.IsFalse(client.DefaultRequestHeaders.Contains(ChatSubmission.GuestHeader));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExportAndErasure_UseExistingCookieOnly(bool enabled)
    {
        var service = new GuestChatCookie(enabled);
        using var client = new HttpClient();
        var cookie = new string('c', 64);
        var browser = new Browser(id => Assert.IsEmpty(Post(service, id, 204, cookie).Response.Headers.SetCookie));
        Assert.IsNull(await service.PrepareAsync(browser, client, authenticated: false, forSend: false));
        var proof = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(cookie)));
        Assert.AreEqual(proof, client.DefaultRequestHeaders.GetValues(ChatSubmission.GuestHeader).Single());

        var cleared = new Browser(id => Post(service, id, 409));
        Assert.IsNotNull(await service.PrepareAsync(cleared, client, authenticated: false, forSend: false));
        Assert.IsFalse(client.DefaultRequestHeaders.Contains(ChatSubmission.GuestHeader));
    }

    // The JS module receives only a one-use check ID and returns no data.
#pragma warning disable BL0016
    sealed class Browser(Action<Guid> post) : IJSRuntime, IJSObjectReference
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import")
                return ValueTask.FromResult((T)(object)this);
            Assert.AreEqual("checkGuestCookie", identifier);
            post((Guid)args!.Single()!);
            return default;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore BL0016
}
