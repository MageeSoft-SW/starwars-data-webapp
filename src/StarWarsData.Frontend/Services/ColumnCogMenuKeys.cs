namespace StarWarsData.Frontend.Services;

/// <summary>Which key presses toggle the focused item of the column chooser (<c>ColumnCogMenu</c>).</summary>
public static class ColumnCogMenuKeys
{
    /// <summary>
    /// Enter and Space toggle. A held-down key (repeat) and any modified press (Ctrl/Alt/Meta shortcuts)
    /// do not, so one press flips one column exactly once.
    /// </summary>
    public static bool IsToggle(string? key, bool repeat, bool ctrl, bool alt, bool meta) => !repeat && !ctrl && !alt && !meta && key is "Enter" or " " or "Spacebar";
}
