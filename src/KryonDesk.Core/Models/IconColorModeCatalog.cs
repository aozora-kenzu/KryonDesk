using System.Collections.Frozen;

namespace KryonDesk.Core.Models;

public enum IconColorMode
{
    Default = 0,
    Colorful = 1
}

public sealed record IconColorModeDefinition(
    IconColorMode Mode,
    string Id,
    string DisplayName,
    string Subtitle);

// Katalog mode warna ikon dan pemetaan warna semantik berdasarkan fungsi untuk aksesibilitas
public static class IconColorModeCatalog
{
    public static IReadOnlyList<IconColorModeDefinition> BuiltInModes { get; } =
    [
        new(IconColorMode.Default, "default", "Default (Monochrome)", "Neutral monochrome icons matching the Antigravity Dark theme"),
        new(IconColorMode.Colorful, "colorful", "Colorful by Function", "Color-coded icons by role for clearer visual distinction")
    ];

    private static readonly FrozenSet<string> BrandIcons = new[]
    {
        "antigravity",
        "claude",
        "gemini",
        "github-copilot",
        "sociabuzz"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> SemanticHexColors =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Folders, Files & Media
            ["folder"] = "#fbbf24",
            ["folder-open"] = "#fbbf24",
            ["folder-add"] = "#f59e0b",
            ["file"] = "#38bdf8",
            ["file-edit"] = "#60a5fa",
            ["book"] = "#fbbf24",
            ["attachment"] = "#f59e0b",
            ["image"] = "#f472b6",

            // Create, Confirm, Run & Positive
            ["plus"] = "#34d399",
            ["check"] = "#34d399",
            ["check-circle"] = "#34d399",
            ["play"] = "#4ade80",
            ["download"] = "#34d399",
            ["upload"] = "#60a5fa",
            ["save"] = "#34d399",
            ["thumbs-up"] = "#34d399",
            ["github"] = "#e5e7eb",
            ["telegram"] = "#38bdf8",

            // Destructive, Stop, Close & Warning
            ["trash"] = "#f87171",
            ["stop"] = "#f87171",
            ["close"] = "#fb7185",
            ["thumbs-down"] = "#f87171",
            ["alert"] = "#f87171",
            ["notification"] = "#fbbf24",
            ["pause"] = "#fbbf24",

            // Git & Version Control
            ["git-branch"] = "#fb923c",
            ["git-commit"] = "#fb923c",
            ["git-fork"] = "#c084fc",

            // AI, Reasoning, Plugins & Automations
            ["sparkles"] = "#a78bfa",
            ["bot"] = "#a78bfa",
            ["plug"] = "#c084fc",
            ["grid"] = "#a78bfa",
            ["clock"] = "#facc15",
            ["flash"] = "#facc15",
            ["cpu"] = "#818cf8",
            ["chart-column"] = "#818cf8",

            // Terminal, Code, Host & Network
            ["terminal"] = "#22d3ee",
            ["code"] = "#38bdf8",
            ["computer"] = "#2dd4bf",
            ["cloud"] = "#38bdf8",
            ["globe"] = "#38bdf8",
            ["external-link"] = "#38bdf8",

            // Security, Keys & Permissions
            ["key"] = "#fbbf24",
            ["lock"] = "#fbbf24",
            ["shield"] = "#2dd4bf",
            ["shield-key"] = "#34d399",
            ["shield-energy"] = "#fb923c",

            // Chat, Search, Utilities & Configuration
            ["chat"] = "#60a5fa",
            ["send"] = "#60a5fa",
            ["pin"] = "#60a5fa",
            ["info"] = "#60a5fa",
            ["search"] = "#38bdf8",
            ["refresh"] = "#38bdf8",
            ["undo"] = "#60a5fa",
            ["text-wrap"] = "#38bdf8",
            ["copy"] = "#60a5fa",
            ["edit"] = "#60a5fa",
            ["eye"] = "#2dd4bf",
            ["at"] = "#a78bfa",
            ["filter"] = "#60a5fa",
            ["sliders"] = "#818cf8",
            ["settings"] = "#818cf8",
            ["paint-board"] = "#c084fc",

            // Navigation, Layout & Window Chrome
            ["sidebar-left"] = "#7dd3fc",
            ["sidebar-right"] = "#7dd3fc",
            ["arrow-left"] = "#93c5fd",
            ["arrow-right"] = "#93c5fd",
            ["arrow-up"] = "#93c5fd",
            ["arrow-down"] = "#93c5fd",
            ["chevron-down"] = "#94a3b8",
            ["chevron-right"] = "#94a3b8",
            ["chevron-up"] = "#94a3b8",
            ["more-horizontal"] = "#94a3b8",
            ["more-vertical"] = "#94a3b8",
            ["minus"] = "#fbbf24",
            ["square"] = "#34d399",
            ["full-screen"] = "#93c5fd",
            ["window-restore"] = "#34d399"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IconColorMode Normalize(IconColorMode mode) =>
        mode == IconColorMode.Colorful ? IconColorMode.Colorful : IconColorMode.Default;

    public static bool IsBrandIcon(string? iconName)
    {
        if (string.IsNullOrWhiteSpace(iconName)) return false;
        var trimmed = iconName.Trim();
        return BrandIcons.Contains(trimmed) ||
               trimmed.StartsWith("connector-", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryGetSemanticColorHex(string? iconName, out string hexColor)
    {
        hexColor = string.Empty;
        if (string.IsNullOrWhiteSpace(iconName)) return false;
        var trimmed = iconName.Trim();
        if (IsBrandIcon(trimmed)) return false;
        return SemanticHexColors.TryGetValue(trimmed, out hexColor!);
    }
}
