namespace StarWarsData.Frontend.Services;

/// <summary>
/// The request the Holocron additions page makes for a global-filter selection. Both site filters go
/// to the API (continuity and realm); either one being "both" is simply left out.
/// </summary>
public static class HolocronAdditionsQuery
{
    public const string Path = "api/holocron/additions";

    public static string Build(string? continuity, string? realm)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrEmpty(continuity))
            parts.Add($"continuity={Uri.EscapeDataString(continuity)}");
        if (!string.IsNullOrEmpty(realm))
            parts.Add($"realm={Uri.EscapeDataString(realm)}");
        return parts.Count == 0 ? Path : $"{Path}?{string.Join('&', parts)}";
    }

    /// <summary>Human wording for the scope an answer was computed for ("Canon", "Star Wars", "Canon and Star Wars"); null when unfiltered.</summary>
    public static string? ScopeText(string? continuity, string? realm)
    {
        var realmText = realm switch
        {
            "Starwars" => "Star Wars",
            "Real" => "Real-world",
            _ => null,
        };
        return (continuity, realmText) switch
        {
            (null or "", null) => null,
            (null or "", var r) => r,
            (var c, null) => c,
            (var c, var r) => $"{c} and {r}",
        };
    }
}
