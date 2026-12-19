using System.Text.Json;
using Microsoft.JSInterop;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Per-table hidden-column memory kept in <c>sessionStorage</c> (survives a refresh in the same tab,
/// never crosses tabs or users). Only the columns the user hid are stored, so a column that is new
/// to a table stays visible by default and "reset" is simply removing the key.
/// </summary>
public sealed class TableColumnPreferences(IJSRuntime js)
{
    public const string KeyPrefix = "swdata.table-columns.";

    /// <summary>Upper bound on remembered columns so a hostile or corrupt value cannot bloat state.</summary>
    public const int MaxHiddenColumns = 500;

    public static string StorageKey(string tableId) => KeyPrefix + tableId.Trim().ToLowerInvariant();

    /// <summary>Parses a stored value; anything malformed means "defaults" (empty set).</summary>
    public static HashSet<string> Parse(string? stored)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stored))
            return result;
        try
        {
            var items = JsonSerializer.Deserialize<string[]>(stored);
            foreach (var item in items ?? [])
            {
                if (!string.IsNullOrEmpty(item) && result.Count < MaxHiddenColumns)
                    result.Add(item);
            }
        }
        catch (JsonException)
        {
            result.Clear();
        }
        return result;
    }

    public static string Serialize(IEnumerable<string> hidden) => JsonSerializer.Serialize(hidden.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxHiddenColumns));

    public async Task<HashSet<string>> LoadHiddenAsync(string tableId)
    {
        try
        {
            return Parse(await js.InvokeAsync<string?>("sessionStorage.getItem", StorageKey(tableId)));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            return [];
        }
    }

    /// <summary>Saves the hidden set; an empty set removes the key so defaults are restored exactly.</summary>
    public async Task SaveHiddenAsync(string tableId, IReadOnlyCollection<string> hidden)
    {
        try
        {
            if (hidden.Count == 0)
                await js.InvokeVoidAsync("sessionStorage.removeItem", StorageKey(tableId));
            else
                await js.InvokeVoidAsync("sessionStorage.setItem", StorageKey(tableId), Serialize(hidden));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException) { }
    }
}
