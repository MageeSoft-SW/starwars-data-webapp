using StarWarsData.Services.AI.Agents.Holocron;

namespace StarWarsData.Tests.Unit;

/// <summary>Issue #84: the Holocron additions view must state its denominator and never divide by zero.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class HolocronAdditionsMathTests
{
    [TestMethod]
    public void Percent_IsAdditionalOverBaseline_NotShareOfTotal()
    {
        Assert.AreEqual(25.0, HolocronAdditionsMath.Percent(25, 100));
        Assert.AreEqual(200.0, HolocronAdditionsMath.Percent(2, 1), "an increase over baseline can exceed 100%");
        Assert.AreEqual(0.03, HolocronAdditionsMath.Percent(3, 10_000));
    }

    [TestMethod]
    public void Percent_NoBaseline_IsNullNotInfinityOrNaN()
    {
        Assert.IsNull(HolocronAdditionsMath.Percent(5, 0));
        Assert.IsNull(HolocronAdditionsMath.Percent(0, 0));
        Assert.IsNull(HolocronAdditionsMath.Percent(5, -1));
    }

    [TestMethod]
    public void EquivalentEdgeKeys_CoverReverseOrientationAndReverseLabel()
    {
        var keys = HolocronAdditionsMath.EquivalentEdgeKeys(1, 2, "mentor_of", "apprentice_of").ToHashSet();
        Assert.Contains(HolocronAdditionsMath.EdgeKey(1, 2, "mentor_of"), keys);
        Assert.Contains(HolocronAdditionsMath.EdgeKey(2, 1, "apprentice_of"), keys, "same fact read from the other end");
        Assert.Contains(HolocronAdditionsMath.EdgeKey(2, 1, "mentor_of"), keys, "symmetric labels");
        Assert.DoesNotContain(HolocronAdditionsMath.EdgeKey(1, 2, "rival_of"), keys);
    }

    [TestMethod]
    public void NormalizeContinuity_OnlyCanonAndLegendsNarrow()
    {
        Assert.AreEqual("Canon", HolocronAdditionsService.NormalizeContinuity("canon"));
        Assert.AreEqual("Legends", HolocronAdditionsService.NormalizeContinuity("Legends"));
        Assert.IsNull(HolocronAdditionsService.NormalizeContinuity("Both"));
        Assert.IsNull(HolocronAdditionsService.NormalizeContinuity("Unknown"));
        Assert.IsNull(HolocronAdditionsService.NormalizeContinuity("nonsense"));
        Assert.IsNull(HolocronAdditionsService.NormalizeContinuity(null));
    }
}
