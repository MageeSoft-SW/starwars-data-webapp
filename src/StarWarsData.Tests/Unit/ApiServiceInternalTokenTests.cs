using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StarWarsData.ApiService.Features.InternalAuth;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// ADR-017: ApiService accepts only requests carrying the internal service token, and trusts the
/// identity headers only on those. The host mirrors Program.cs: the middleware first, then a probe
/// endpoint that reports what <see cref="IInternalCaller"/> resolved.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ApiServiceInternalTokenTests
{
    const string Token = "test-internal-token-0123456789";

    [TestMethod]
    public async Task Request_without_token_is_refused_with_empty_401()
    {
        await using var host = await ProbeHost.StartAsync(Token);
        using var response = await host.SendAsync(token: null, userId: "u1", roles: "admin");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("", await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, host.ProbeHits, "nothing downstream of the middleware may run");
    }

    [TestMethod]
    public async Task Spoofed_admin_role_with_wrong_token_is_refused()
    {
        await using var host = await ProbeHost.StartAsync(Token);
        using var response = await host.SendAsync(token: "not-the-token", userId: "u1", roles: "admin");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, host.ProbeHits);
    }

    [TestMethod]
    public async Task Valid_token_passes_and_identity_headers_are_read()
    {
        await using var host = await ProbeHost.StartAsync(Token);
        using var response = await host.SendAsync(Token, userId: "u1", roles: "user, admin");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("u1|True|True|user,admin", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Valid_token_without_identity_is_an_anonymous_caller()
    {
        await using var host = await ProbeHost.StartAsync(Token);
        using var response = await host.SendAsync(Token, userId: "", roles: null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("|False|False|", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Health_endpoints_are_exempt()
    {
        await using var host = await ProbeHost.StartAsync(Token);
        using var response = await host.Client.GetAsync("/health");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task Empty_configured_token_skips_the_check()
    {
        // Only reachable in Development: EnsureConfigured fails startup everywhere else.
        await using var host = await ProbeHost.StartAsync(configuredToken: "");
        using var response = await host.SendAsync(token: null, userId: null, roles: null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public void Missing_token_fails_startup_outside_Development()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => InternalApiToken.EnsureConfigured(new FakeEnvironment(Environments.Production), ""));
        Assert.ThrowsExactly<InvalidOperationException>(() => InternalApiToken.EnsureConfigured(new FakeEnvironment("Eval"), null));
        InternalApiToken.EnsureConfigured(new FakeEnvironment(Environments.Development), "");
        InternalApiToken.EnsureConfigured(new FakeEnvironment(Environments.Production), Token);
    }

    [TestMethod]
    public void Token_comparison_rejects_prefixes_and_empties()
    {
        var token = new InternalApiToken(Token);
        Assert.IsTrue(token.Matches(Token));
        Assert.IsFalse(token.Matches(Token[..^1]));
        Assert.IsFalse(token.Matches(Token + "x"));
        Assert.IsFalse(token.Matches(""));
        Assert.IsFalse(token.Matches(null));
        Assert.IsFalse(new InternalApiToken("").Matches(""));
    }

    sealed class ProbeHost : IAsyncDisposable
    {
        readonly WebApplication _app;
        int _probeHits;

        ProbeHost(WebApplication app) => _app = app;

        public HttpClient Client { get; private set; } = null!;
        public int ProbeHits => _probeHits;

        public static async Task<ProbeHost> StartAsync(string configuredToken)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<IInternalCaller, InternalCaller>();
            builder.Services.AddSingleton(new InternalApiToken(configuredToken));

            var app = builder.Build();
            var host = new ProbeHost(app);
            app.UseMiddleware<InternalCallerMiddleware>();
            app.MapGet("/health", () => "Healthy");
            app.MapPost("/probe", (IInternalCaller caller) =>
            {
                Interlocked.Increment(ref host._probeHits);
                return $"{caller.UserId}|{caller.IsAuthenticated}|{caller.IsAdmin}|{string.Join(",", caller.Roles)}";
            });
            await app.StartAsync();
            host.Client = app.GetTestServer().CreateClient();
            return host;
        }

        public Task<HttpResponseMessage> SendAsync(string? token, string? userId, string? roles)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/probe");
            if (token is not null)
                request.Headers.Add(InternalCallerMiddleware.TokenHeader, token);
            if (userId is not null)
                request.Headers.Add(InternalCaller.UserIdHeader, userId);
            if (roles is not null)
                request.Headers.Add(InternalCaller.RolesHeader, roles);
            return Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
