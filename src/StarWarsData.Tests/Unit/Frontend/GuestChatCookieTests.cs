using Microsoft.AspNetCore.Http;
using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class GuestChatCookieTests
{
    [TestMethod]
    public async Task GuestCapability_IsHostOnlyAndHttpOnly_AndOnlyADigestLeavesTheFrontend()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.Accept = "text/html";
        await GuestChatCookie.IssueAsync(context, _ => Task.CompletedTask);
        var header = context.Response.GetTypedHeaders().SetCookie.Single();
        Assert.AreEqual(GuestChatCookie.Name, header.Name.Value);
        Assert.IsTrue(header.HttpOnly && header.Secure);
        Assert.IsFalse(header.Domain.HasValue);
        Assert.AreEqual("/", header.Path.Value);
        Assert.AreEqual(TimeSpan.FromDays(31), header.MaxAge);
        Assert.AreEqual(64, header.Value.Length);

        var circuit = new DefaultHttpContext();
        Assert.IsNull(GuestChatCookie.Proof(circuit));
        circuit.Request.Headers.Cookie = $"{GuestChatCookie.Name}=bad";
        Assert.IsNull(GuestChatCookie.Proof(circuit));
        circuit.Request.Headers.Cookie = $"{GuestChatCookie.Name}={header.Value}";
        var proof = GuestChatCookie.Proof(circuit);
        Assert.IsNotNull(proof);
        Assert.AreEqual(64, proof.Length);
        Assert.AreNotEqual(header.Value.Value, proof);
    }
}
