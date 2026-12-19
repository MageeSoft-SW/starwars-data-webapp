using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

/// <summary>The additions page must send the whole site filter (continuity and realm) to the API.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class HolocronAdditionsQueryTests
{
    [TestMethod]
    [DataRow(null, null, "api/holocron/additions")]
    [DataRow("", "", "api/holocron/additions")]
    [DataRow("Canon", null, "api/holocron/additions?continuity=Canon")]
    [DataRow(null, "Real", "api/holocron/additions?realm=Real")]
    [DataRow("Canon", "Starwars", "api/holocron/additions?continuity=Canon&realm=Starwars")]
    public void Build_CarriesBothFilters(string? continuity, string? realm, string expected) => Assert.AreEqual(expected, HolocronAdditionsQuery.Build(continuity, realm));

    [TestMethod]
    public void Build_AfterAFilterChange_ProducesADifferentRequest()
    {
        var before = HolocronAdditionsQuery.Build("Canon", "Starwars");
        var after = HolocronAdditionsQuery.Build("Legends", "Starwars");
        Assert.AreNotEqual(before, after);
    }

    [TestMethod]
    [DataRow(null, null, null)]
    [DataRow("Canon", null, "Canon")]
    [DataRow(null, "Starwars", "Star Wars")]
    [DataRow("Legends", "Real", "Legends and Real-world")]
    public void ScopeText_NamesTheScope(string? continuity, string? realm, string? expected) => Assert.AreEqual(expected, HolocronAdditionsQuery.ScopeText(continuity, realm));
}
