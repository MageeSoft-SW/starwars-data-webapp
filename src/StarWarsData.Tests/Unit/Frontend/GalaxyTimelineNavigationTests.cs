using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

/// <summary>Issue #84: "show me 382 BBY please" must select -382 — and refuse or flag what it cannot select.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class GalaxyTimelineNavigationTests
{
    [TestMethod]
    [DataRow(382, "BBY", -382)]
    [DataRow(382, "bby", -382)]
    [DataRow(4, "ABY", 4)]
    [DataRow(4, "a.b.y.", 4)]
    [DataRow(0, "BBY", 0)]
    [DataRow(-382, null, -382)]
    [DataRow(25, null, 25)]
    public void TryToSignedYear_Accepts(int year, string? era, int expected)
    {
        Assert.IsTrue(GalaxyTimelineNavigation.TryToSignedYear(year, era, out var signed, out _));
        Assert.AreEqual(expected, signed);
    }

    [TestMethod]
    [DataRow(382, "AD")]
    [DataRow(382, "BBYY")]
    [DataRow(-382, "BBY")]
    [DataRow(int.MaxValue, null)]
    [DataRow(int.MinValue, "BBY")]
    public void TryToSignedYear_Rejects(int year, string? era)
    {
        Assert.IsFalse(GalaxyTimelineNavigation.TryToSignedYear(year, era, out _, out var error));
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void Resolve_ExactYear_IsSelected()
    {
        var r = GalaxyTimelineNavigation.Resolve(-382, [-400, -382, -300, 0], -400, 140);
        Assert.AreEqual(TimelineYearOutcome.Exact, r.Outcome);
        Assert.AreEqual(-382, r.Year);
        StringAssert.Contains(r.Message, "382 BBY");
    }

    [TestMethod]
    public void Resolve_MissingYear_PicksNearestAndSaysSo()
    {
        var r = GalaxyTimelineNavigation.Resolve(-382, [-400, -380, -300], -400, 140);
        Assert.AreEqual(TimelineYearOutcome.Nearest, r.Outcome);
        Assert.AreEqual(-380, r.Year);
        StringAssert.Contains(r.Message, "closest");
    }

    [TestMethod]
    public void Resolve_TieBreaksToEarlierYear()
    {
        var r = GalaxyTimelineNavigation.Resolve(-5, [-10, 0], -10, 0);
        Assert.AreEqual(-10, r.Year);
    }

    [TestMethod]
    public void Resolve_OutsideRange_SelectsNothingAndNamesRange()
    {
        var r = GalaxyTimelineNavigation.Resolve(-5000, [-400, 0, 140], -400, 140);
        Assert.AreEqual(TimelineYearOutcome.OutOfRange, r.Outcome);
        Assert.IsNull(r.Year);
        StringAssert.Contains(r.Message, "400 BBY");
        StringAssert.Contains(r.Message, "140 ABY");
    }

    [TestMethod]
    public void Resolve_NothingAvailable_IsNoData()
    {
        var r = GalaxyTimelineNavigation.Resolve(-382, [], -400, 140);
        Assert.AreEqual(TimelineYearOutcome.NoData, r.Outcome);
        Assert.IsFalse(r.Selected);
    }

    [TestMethod]
    public void BuildUrl_UsesSignedYearAndTimelineMode()
    {
        Assert.AreEqual("/galaxy-map?mode=timeline&year=-382", GalaxyTimelineNavigation.BuildUrl(-382));
        Assert.AreEqual("/galaxy-map?mode=timeline&year=4", GalaxyTimelineNavigation.BuildUrl(4));
    }

    [TestMethod]
    public void Format_ZeroIsBby_MatchesThePage()
    {
        Assert.AreEqual("0 BBY", GalaxyTimelineNavigation.Format(0));
        Assert.AreEqual("19 BBY", GalaxyTimelineNavigation.Format(-19));
        Assert.AreEqual("35 ABY", GalaxyTimelineNavigation.Format(35));
    }
}
