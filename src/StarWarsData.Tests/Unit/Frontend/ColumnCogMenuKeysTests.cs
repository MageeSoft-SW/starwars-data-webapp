using StarWarsData.Frontend.Services;

namespace StarWarsData.Tests.Unit.Frontend;

/// <summary>Column chooser: Enter/Space on the focused item toggle it once; nothing else does.</summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ColumnCogMenuKeysTests
{
    [TestMethod]
    [DataRow("Enter")]
    [DataRow(" ")]
    [DataRow("Spacebar")]
    public void EnterAndSpace_Toggle(string key) => Assert.IsTrue(ColumnCogMenuKeys.IsToggle(key, repeat: false, ctrl: false, alt: false, meta: false));

    [TestMethod]
    [DataRow("Tab")]
    [DataRow("ArrowDown")]
    [DataRow("Escape")]
    [DataRow("a")]
    [DataRow(null)]
    public void OtherKeys_DoNotToggle(string? key) => Assert.IsFalse(ColumnCogMenuKeys.IsToggle(key, false, false, false, false));

    [TestMethod]
    public void HeldDownKey_TogglesOnlyOnTheFirstPress() => Assert.IsFalse(ColumnCogMenuKeys.IsToggle("Enter", repeat: true, false, false, false));

    [TestMethod]
    public void ModifiedPress_IsNotAToggle()
    {
        Assert.IsFalse(ColumnCogMenuKeys.IsToggle(" ", false, ctrl: true, false, false));
        Assert.IsFalse(ColumnCogMenuKeys.IsToggle("Enter", false, false, alt: true, false));
        Assert.IsFalse(ColumnCogMenuKeys.IsToggle("Enter", false, false, false, meta: true));
    }
}
