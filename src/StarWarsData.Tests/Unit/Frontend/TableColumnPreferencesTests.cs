using Microsoft.JSInterop;
using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

/// <summary>Issue #84: column visibility is remembered per table in sessionStorage; defaults stay intact.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class TableColumnPreferencesTests
{
    [TestMethod]
    public void Parse_NullEmptyOrMalformed_MeansDefaults()
    {
        Assert.AreEqual(0, TableColumnPreferences.Parse(null).Count);
        Assert.AreEqual(0, TableColumnPreferences.Parse("").Count);
        Assert.AreEqual(0, TableColumnPreferences.Parse("{not json").Count);
        Assert.AreEqual(0, TableColumnPreferences.Parse("{\"a\":1}").Count);
    }

    [TestMethod]
    public void Serialize_RoundTrips_AndIsStable()
    {
        var json = TableColumnPreferences.Serialize(["Image", "Affiliation", "Image"]);
        CollectionAssert.AreEquivalent(new[] { "Affiliation", "Image" }, TableColumnPreferences.Parse(json).ToArray());
        Assert.AreEqual(json, TableColumnPreferences.Serialize(["Affiliation", "Image"]));
    }

    [TestMethod]
    public void Parse_CapsHostileValue()
    {
        var json = TableColumnPreferences.Serialize(Enumerable.Range(0, 5000).Select(i => $"c{i}"));
        Assert.IsTrue(TableColumnPreferences.Parse(json).Count <= TableColumnPreferences.MaxHiddenColumns);
    }

    [TestMethod]
    public void StorageKey_IsPerTable_AndCaseInsensitive()
    {
        Assert.AreNotEqual(TableColumnPreferences.StorageKey("character_infobox"), TableColumnPreferences.StorageKey("planet_infobox"));
        Assert.AreEqual(TableColumnPreferences.StorageKey("Planet"), TableColumnPreferences.StorageKey(" planet "));
    }

    [TestMethod]
    public async Task SaveLoadReset_UsesSessionStorage_AndEmptyRemovesKey()
    {
        var js = new FakeStorage();
        var prefs = new TableColumnPreferences(js);

        await prefs.SaveHiddenAsync("character_infobox", ["Image"]);
        await prefs.SaveHiddenAsync("planet_infobox", ["Climate"]);

        CollectionAssert.AreEqual(new[] { "Image" }, (await prefs.LoadHiddenAsync("character_infobox")).ToArray());
        CollectionAssert.AreEqual(new[] { "Climate" }, (await prefs.LoadHiddenAsync("planet_infobox")).ToArray());

        await prefs.SaveHiddenAsync("character_infobox", []);
        Assert.AreEqual(0, (await prefs.LoadHiddenAsync("character_infobox")).Count);
        Assert.IsFalse(js.Items.ContainsKey(TableColumnPreferences.StorageKey("character_infobox")));
        Assert.AreEqual(1, js.Items.Count, "other tables untouched by reset");
    }

    [TestMethod]
    public async Task Load_WhenStorageUnavailable_FallsBackToDefaults()
    {
        var prefs = new TableColumnPreferences(new FakeStorage { Throw = true });
        Assert.AreEqual(0, (await prefs.LoadHiddenAsync("x")).Count);
        await prefs.SaveHiddenAsync("x", ["a"]); // must not throw
    }

#pragma warning disable BL0016
    private sealed class FakeStorage : IJSRuntime
    {
        public Dictionary<string, string> Items { get; } = [];
        public bool Throw { get; init; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => Answer<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => Answer<TValue>(identifier, args);

        private async ValueTask<TValue> Answer<TValue>(string identifier, object?[]? args)
        {
            await Task.Yield();
            if (Throw)
                throw new JSException("boom");
            var key = (string)args![0]!;
            switch (identifier)
            {
                case "sessionStorage.getItem":
                    return (TValue)(object?)(Items.TryGetValue(key, out var v) ? v : null)!;
                case "sessionStorage.setItem":
                    Items[key] = (string)args[1]!;
                    break;
                case "sessionStorage.removeItem":
                    Items.Remove(key);
                    break;
            }
            return default!;
        }
    }
#pragma warning restore BL0016
}
