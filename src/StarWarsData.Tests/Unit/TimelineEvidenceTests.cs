using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.Agents.CharacterTimelines.Workflows;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class TimelineEvidenceTests
{
    const string Article = "https://starwars.fandom.com/wiki/Example";
    const string Passage = "The pilot returned to the base.";
    static readonly PageBatch Batch = new(0, [new PageContent(42, "Example", Article, null, "Homeworld of the pilot was Naboo", Passage)]);
    static readonly BatchEventSchema Event = new("Mission", "Return", "Narrative", null, "Before", ["After"], 2, "BBY", null, null, [], "Example", Passage);

    [TestMethod]
    public void Extraction_RequiresVerbatimEvidenceFromTheNamedPage()
    {
        var item = BatchExtractionExecutor.Attribute(Event, Batch);
        Assert.AreEqual(Article, item.SourceWikiUrl);
        Assert.AreEqual(Passage, item.Evidence);
        Assert.AreEqual("Homeworld of the pilot", BatchExtractionExecutor.Attribute(Event with { Evidence = "Homeworld of the pilot" }, Batch).Evidence);
        Assert.IsNull(BatchExtractionExecutor.Attribute(Event with { Evidence = "The pilot escaped from the base." }, Batch).Evidence);
        Assert.IsNull(BatchExtractionExecutor.Attribute(Event with { Evidence = "pilot" }, Batch).Evidence);
        var invented = BatchExtractionExecutor.Attribute(Event with { SourcePageTitle = "Somewhere else" }, Batch);
        Assert.IsNull(invented.Evidence);
        Assert.AreEqual("", invented.SourceWikiUrl);
    }

    [TestMethod]
    public void Consolidation_PrefersEvidenceAndKeepsDistinctMissionsInTheSameYear()
    {
        var original = BatchExtractionExecutor.Attribute(Event, Batch);
        var duplicate = original with { Evidence = null, Narrative = new string('x', 200) };
        var other = original with { Description = "Rescue" };
        var events = EventConsolidatorExecutor.Consolidate([duplicate, original, other]);
        CollectionAssert.AreEqual(new[] { original, other }, events);
    }

    [TestMethod]
    public void Review_PreservesEvidenceAndRejectsUnknownIndices()
    {
        var item = BatchExtractionExecutor.Attribute(Event, Batch);
        var restored = BsonSerializer.Deserialize<ExtractedEvent>(item.ToBson());
        Assert.AreEqual(Passage, restored.Evidence);
        var selected = EventReviewExecutor.SelectEvents([item, restored], [1, 1]);
        Assert.AreSame(restored, selected.Single());
        Assert.Throws<InvalidOperationException>(() => EventReviewExecutor.SelectEvents([item], [1]));
        Assert.Throws<InvalidOperationException>(() => EventReviewExecutor.SelectEvents([item], [-1]));
    }

    [TestMethod]
    public void Citation_UsesStoredSourceOrderAndDoesNotTrustLegacyUrls()
    {
        var source = new SourcePage { Title = "Example", WikiUrl = Article };
        var timeline = new CharacterTimeline { Sources = [new SourcePage(), source] };
        var evt = new CharacterEvent { SourcePageTitle = source.Title, SourceWikiUrl = Article };
        Assert.AreEqual(0, timeline.CitationNumber(evt));
        evt.Evidence = Passage;
        Assert.AreEqual(2, timeline.CitationNumber(evt));
        evt.SourceWikiUrl = "https://starwars.fandom.com/wiki/Other";
        Assert.AreEqual(0, timeline.CitationNumber(evt));
        source.WikiUrl = evt.SourceWikiUrl = "https://starwars.fandom.com.example.org/wiki/Example";
        Assert.AreEqual(0, timeline.CitationNumber(evt));
    }
}
