using StarWarsData.Services.AI.Agents.Holocron;
using StarWarsData.Services.KnowledgeGraph;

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
    public void Ledger_ReversedSpellingOfOneFact_IsRejected()
    {
        var ledger = new RelationshipDedup.Tracker();
        Assert.IsTrue(ledger.TryAdd(1, 2, "master_of"));
        Assert.IsFalse(ledger.TryAdd(2, 1, "apprentice_of"), "the same fact read from the other end");
        Assert.IsFalse(ledger.TryAdd(1, 2, "master_of"));
    }

    [TestMethod]
    public void Ledger_SymmetricLabel_ReadsTheSameFromBothEnds()
    {
        var ledger = new RelationshipDedup.Tracker();
        Assert.IsTrue(ledger.TryAdd(1, 2, "sibling_of"));
        Assert.IsFalse(ledger.TryAdd(2, 1, "sibling_of"));
        Assert.IsTrue(ledger.TryAdd(1, 3, "sibling_of"), "a different sibling");
    }

    [TestMethod]
    public void Ledger_OppositeDirectedLabel_IsADifferentRelationship()
    {
        var ledger = new RelationshipDedup.Tracker();
        Assert.IsTrue(ledger.TryAdd(1, 2, "parent_of"));
        Assert.IsTrue(ledger.TryAdd(2, 1, "parent_of"), "A parent_of B does not imply B parent_of A");
        Assert.IsFalse(ledger.TryAdd(2, 1, "child_of"), "but it is the reverse spelling of A parent_of B");
    }

    [TestMethod]
    public void Ledger_StoredReverse_CoversLabelsTheRegistryDoesNotKnow()
    {
        Assert.IsNull(HolocronAdditionsMath.ReverseOf("custom_forward"));
        var ledger = new RelationshipDedup.Tracker();
        Assert.IsTrue(ledger.TryAdd(1, 2, "custom_forward", "custom_reverse"));
        Assert.IsFalse(ledger.TryAdd(2, 1, "custom_reverse"));
    }

    [TestMethod]
    public void ReverseOf_UsesTheGraphsOwnLabelRegistry()
    {
        Assert.AreEqual("child_of", HolocronAdditionsMath.ReverseOf("parent_of"));
        Assert.AreEqual("sibling_of", HolocronAdditionsMath.ReverseOf("sibling_of"));
    }

    [TestMethod]
    [DataRow("Canon", "Starwars", "Canon", "Starwars", true)]
    [DataRow("Canon", "Starwars", "Canon", null, true)]
    [DataRow("Canon", "Starwars", "Canon", "Unknown", true)]
    [DataRow("Canon", "Starwars", "Legends", "Starwars", false)]
    [DataRow("Canon", "Starwars", "Canon", "Real", false)]
    [DataRow(null, "Starwars", "Legends", "Starwars", true)]
    [DataRow(null, "Starwars", "Legends", "Real", false)]
    [DataRow("Legends", null, "Legends", "Real", true)]
    [DataRow("Legends", null, "Canon", "Real", false)]
    [DataRow(null, null, "Unknown", "Real", true)]
    public void Scope_NodeInScope_RequiresContinuityAndRealm(string? scopeContinuity, string? scopeRealm, string nodeContinuity, string? nodeRealm, bool expected)
    {
        var scope = HolocronAdditionsScope.Create(scopeContinuity, scopeRealm);
        Assert.AreEqual(expected, scope.NodeInScope(nodeContinuity, nodeRealm));
    }

    [TestMethod]
    public void Scope_NormalizesBothFiltersAndKeysTheCacheOnBoth()
    {
        Assert.AreEqual("Starwars", HolocronAdditionsScope.NormalizeRealm("starwars"));
        Assert.AreEqual("Real", HolocronAdditionsScope.NormalizeRealm("REAL"));
        Assert.IsNull(HolocronAdditionsScope.NormalizeRealm("Unknown"));
        Assert.IsNull(HolocronAdditionsScope.NormalizeRealm("nonsense"));
        Assert.IsNull(HolocronAdditionsScope.NormalizeRealm(null));

        var keys = new[]
        {
            HolocronAdditionsScope.Create(null, null).CacheKey,
            HolocronAdditionsScope.Create("Canon", null).CacheKey,
            HolocronAdditionsScope.Create(null, "Starwars").CacheKey,
            HolocronAdditionsScope.Create("Canon", "Starwars").CacheKey,
            HolocronAdditionsScope.Create("Canon", "Real").CacheKey,
        };
        Assert.HasCount(keys.Length, keys.Distinct());
        Assert.AreEqual(HolocronAdditionsScope.Create("Both", "Unknown").CacheKey, HolocronAdditionsScope.All.CacheKey);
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
