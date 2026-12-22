using System.Text.Json;
using Microsoft.Extensions.AI;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;
using StarWarsData.Services.AI.Guardrails;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class CharacterTimelineToolkitTests
{
    const int PageId = 452582;
    const string ArticleUrl = "https://starwars.fandom.com/wiki/Source_article";

    [TestMethod]
    public async Task Lookup_OrdersEventsAndDistinguishesLegacySourcesFromExcerpts()
    {
        var timeline = new CharacterTimeline
        {
            CharacterPageId = PageId,
            CharacterTitle = "Example character",
            Continuity = Continuity.Canon,
            Events =
            [
                new()
                {
                    Description = "Legacy milestone",
                    SourcePageTitle = "Source article",
                    SourceWikiUrl = ArticleUrl,
                },
                new()
                {
                    Description = "Early milestone",
                    Year = 20,
                    Demarcation = Demarcation.Bby,
                    Evidence = "An excerpt from the article.",
                    SourcePageTitle = "Source article",
                    SourceWikiUrl = ArticleUrl,
                },
            ],
            Sources =
            [
                new()
                {
                    PageId = 118,
                    Title = "Source article",
                    WikiUrl = ArticleUrl,
                },
            ],
        };
        var toolkit = new CharacterTimelineToolkit((id, _) => Task.FromResult(id == PageId ? timeline : null));

        var result = await InvokeAsync(toolkit, PageId);
        var timelineUrl = result.GetProperty("timelineUrl").GetString();
        Assert.AreEqual($"/character-timelines/{PageId}", timelineUrl);
        var events = result.GetProperty("events");
        Assert.AreEqual("Early milestone", events[0].GetProperty("description").GetString());
        Assert.AreEqual(118, events[0].GetProperty("sourcePage").GetProperty("pageId").GetInt32());
        Assert.AreEqual("An excerpt from the article.", events[0].GetProperty("evidence").GetString());
        Assert.AreEqual("Legacy milestone", events[1].GetProperty("description").GetString());
        Assert.AreEqual(118, events[1].GetProperty("sourcePage").GetProperty("pageId").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, events[1].GetProperty("evidence").ValueKind);

        var evidence = new ToolEvidence();
        evidence.AddToolResult(result);
        var verifier = new LinkVerifier(evidence);
        Assert.AreEqual(LinkAction.Keep, verifier.Verify("Full character timeline", timelineUrl!).Action);
        Assert.AreEqual(LinkAction.Keep, verifier.Verify("Source article", ArticleUrl).Action);
    }

    [TestMethod]
    public async Task Lookup_MissingAndOutsideSiteContinuity_ReturnUnavailable()
    {
        var timeline = new CharacterTimeline { CharacterPageId = PageId, Continuity = Continuity.Legends };
        var toolkit = new CharacterTimelineToolkit((id, _) => Task.FromResult(id == PageId ? timeline : null), new FixedToolFilterContext(Continuity.Canon));

        Assert.IsFalse((await InvokeAsync(toolkit, PageId)).GetProperty("found").GetBoolean());
        Assert.IsFalse((await InvokeAsync(toolkit, PageId + 1)).GetProperty("found").GetBoolean());
        var explicitLookup = await InvokeAsync(toolkit, PageId, ("continuity", "Legends"));
        Assert.IsTrue(explicitLookup.GetProperty("found").GetBoolean());
        StringAssert.Contains(explicitLookup.GetProperty("note").GetString(), "site is filtered to Canon");
    }

    [TestMethod]
    public async Task Lookup_ContinuesFromNextOffset()
    {
        var timeline = new CharacterTimeline
        {
            CharacterPageId = PageId,
            Events = Enumerable.Range(1, 31).Reverse().Select(year => new CharacterEvent { Year = year, Demarcation = Demarcation.Aby }).ToList(),
        };
        var toolkit = new CharacterTimelineToolkit((_, _) => Task.FromResult<CharacterTimeline?>(timeline));

        var first = await InvokeAsync(toolkit, PageId);
        Assert.AreEqual(31, first.GetProperty("totalEvents").GetInt32());
        Assert.AreEqual(30, first.GetProperty("events").GetArrayLength());

        var next = await InvokeAsync(toolkit, PageId, ("offset", first.GetProperty("nextOffset").GetInt32()));
        Assert.AreEqual(31, next.GetProperty("events")[0].GetProperty("year").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, next.GetProperty("nextOffset").ValueKind);
    }

    static async Task<JsonElement> InvokeAsync(CharacterTimelineToolkit toolkit, int pageId, params (string Name, object Value)[] optionalArgs)
    {
        var tool = toolkit.AsAIFunction(JsonSerializerOptions.Web);
        var args = new AIFunctionArguments { ["pageId"] = JsonSerializer.SerializeToElement(pageId) };
        foreach (var (name, value) in optionalArgs)
            args[name] = JsonSerializer.SerializeToElement(value);
        return (JsonElement)(await tool.InvokeAsync(args))!;
    }
}
