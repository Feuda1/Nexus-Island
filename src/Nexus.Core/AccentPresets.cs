namespace Nexus.Core;

/// <summary>One accent-color preset (CUST-1): id, display name, ARGB hex.</summary>
public sealed record AccentPreset(string Id, string Name, string ArgbHex);

/// <summary>
/// Built-in accent presets for the island. "default" means "the theme's own
/// accent" (Dark #5E9BFF, Light #0A6CFF) — selecting it removes the runtime
/// override entirely so the theme token stays the single source; the hex
/// carried here is only the Dark swatch used to paint the chip label.
/// </summary>
public static class AccentPresets
{
    public const string DefaultId = "default";

    private static readonly AccentPreset[] Presets =
    {
        new("default", "Синий", "#FF5E9BFF"),
        new("violet", "Фиолет", "#FF9B7BFF"),
        new("teal", "Бирюза", "#FF2DD4BF"),
        new("amber", "Янтарь", "#FFF5A623"),
        new("rose", "Роза", "#FFFF7BA9"),
        new("green", "Зелень", "#FF4ADE80"),
    };

    public static IReadOnlyList<AccentPreset> All => Presets;

    /// <summary>Preset with the given id (case-insensitive), else the default preset.</summary>
    public static AccentPreset ById(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (AccentPreset preset in Presets)
            {
                if (string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return preset;
                }
            }
        }

        return Presets.First(p => string.Equals(p.Id, DefaultId, StringComparison.Ordinal));
    }
}
