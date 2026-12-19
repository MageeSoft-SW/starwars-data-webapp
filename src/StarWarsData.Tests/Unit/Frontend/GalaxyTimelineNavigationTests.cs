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
    [DataRow(int.MinValue)]
    [DataRow(int.MaxValue)]
    public void Resolve_ExtremeUrlYear_IsOutOfRangeWithoutThrowing(int requested)
    {
        var r = GalaxyTimelineNavigation.Resolve(requested, [-400, 0], -400, 140);
        Assert.AreEqual(TimelineYearOutcome.OutOfRange, r.Outcome);
        Assert.IsNull(r.Year);
        StringAssert.Contains(r.Message, "outside the timeline");
        Assert.AreEqual("2147483648 BBY", GalaxyTimelineNavigation.Format(int.MinValue));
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

    [TestMethod]
    public void BuildUrl_WithRequestId_IsADistinctUrlPerCall()
    {
        Assert.AreEqual("/galaxy-map?mode=timeline&year=-382&req=ab12", GalaxyTimelineNavigation.BuildUrl(-382, "ab12"));
        Assert.AreNotEqual(GalaxyTimelineNavigation.BuildUrl(-382, "a"), GalaxyTimelineNavigation.BuildUrl(-382, "b"), "the same year asked twice must not be the same URL");
    }

    [TestMethod]
    public void TryParseLink_SameYearAgainWithNewRequestId_IsANewLink()
    {
        var first = GalaxyTimelineNavigation.TryParseLink("timeline", -382, "a");
        var repeat = GalaxyTimelineNavigation.TryParseLink("TIMELINE", -382, "a");
        var again = GalaxyTimelineNavigation.TryParseLink("timeline", -382, "b");

        Assert.AreEqual(first, repeat, "a re-render with the same query is not a new request");
        Assert.AreNotEqual(first, again, "asking again for the same year after moving by hand is");
        Assert.IsNull(GalaxyTimelineNavigation.TryParseLink("overview", -382, "a"));
        Assert.IsNull(GalaxyTimelineNavigation.TryParseLink("timeline", null, "a"));
    }

    [TestMethod]
    public void PlanApply_RepeatedExplicitRequestWhileAlreadyOnTheTimeline_ReloadsTheRequestedYear()
    {
        var years = new[] { -400, -382, 0, 4 };
        var resolution = GalaxyTimelineNavigation.Resolve(-382, years, -400, 4);

        var plan = GalaxyTimelineNavigation.PlanApply(resolution, alreadyTimeline: true);

        Assert.AreEqual(-382, plan.Year);
        Assert.IsTrue(plan.ReloadYear, "the user moved to 400 BBY by hand; the same request must still reload 382 BBY");
        Assert.IsFalse(plan.SwitchToTimeline);
    }

    [TestMethod]
    public void PlanApply_FromAnotherMode_SwitchesToTheTimelineAtTheYear()
    {
        var plan = GalaxyTimelineNavigation.PlanApply(GalaxyTimelineNavigation.Resolve(-382, new[] { -382 }, -400, 4), alreadyTimeline: false);

        Assert.AreEqual(-382, plan.Year);
        Assert.IsTrue(plan.SwitchToTimeline);
        Assert.IsFalse(plan.ReloadYear);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PlanApply_OutOfRange_ChangesNothing_SoNoDefaultYearIsLoaded(bool alreadyTimeline)
    {
        var plan = GalaxyTimelineNavigation.PlanApply(GalaxyTimelineNavigation.Resolve(-9999, new[] { -400, 4 }, -400, 4), alreadyTimeline);

        Assert.IsNull(plan.Year);
        Assert.IsFalse(plan.SwitchToTimeline);
        Assert.IsFalse(plan.ReloadYear);
    }

    [TestMethod]
    public void PlanApply_NoDataYet_ChangesNothing()
    {
        var plan = GalaxyTimelineNavigation.PlanApply(GalaxyTimelineNavigation.Resolve(-382, Array.Empty<int>(), -400, 4), alreadyTimeline: false);

        Assert.IsFalse(plan.SwitchToTimeline || plan.ReloadYear);
    }
}
