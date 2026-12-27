using System.Text.Json.Serialization;

namespace KryonDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ChatBoldWeight
{
    Medium = 500,
    SemiBold = 600,
    Bold = 700,
    ExtraBold = 800
}

// Pengaturan warna dan tipografi teks Bold khusus View Chat (tersimpan di data/settings.json)
public sealed class ChatAppearanceSettings
{
    public string PresetId { get; set; } = ChatAppearanceCatalog.DefaultPresetId;
    public string CanvasBackground { get; set; } = "#000000";
    public string UserBubbleBackground { get; set; } = "#16161a";
    public string UserBubbleBorder { get; set; } = "#24242a";
    public string UserTextColor { get; set; } = "#f3f4f6";
    public string AssistantTextColor { get; set; } = "#e5e7eb";
    public string BoldTextColor { get; set; } = "#f3f4f6";
    public ChatBoldWeight BoldWeight { get; set; } = ChatBoldWeight.Bold;
    public string InlineCodeBackground { get; set; } = "#181820";
    public string InlineCodeTextColor { get; set; } = "#93c5fd";
    public string CodeBlockBackground { get; set; } = "#0d0d10";
    public string ComposerBackground { get; set; } = "#121215";
    public string AccentColor { get; set; } = "#60a5fa";

    public ChatAppearanceSettings Clone() => new()
    {
        PresetId = PresetId,
        CanvasBackground = CanvasBackground,
        UserBubbleBackground = UserBubbleBackground,
        UserBubbleBorder = UserBubbleBorder,
        UserTextColor = UserTextColor,
        AssistantTextColor = AssistantTextColor,
        BoldTextColor = BoldTextColor,
        BoldWeight = BoldWeight,
        InlineCodeBackground = InlineCodeBackground,
        InlineCodeTextColor = InlineCodeTextColor,
        CodeBlockBackground = CodeBlockBackground,
        ComposerBackground = ComposerBackground,
        AccentColor = AccentColor
    };

    public bool ColorsAndWeightEqual(ChatAppearanceSettings? other)
    {
        if (other is null) return false;
        return BoldWeight == other.BoldWeight
               && Eq(CanvasBackground, other.CanvasBackground)
               && Eq(UserBubbleBackground, other.UserBubbleBackground)
               && Eq(UserBubbleBorder, other.UserBubbleBorder)
               && Eq(UserTextColor, other.UserTextColor)
               && Eq(AssistantTextColor, other.AssistantTextColor)
               && Eq(BoldTextColor, other.BoldTextColor)
               && Eq(InlineCodeBackground, other.InlineCodeBackground)
               && Eq(InlineCodeTextColor, other.InlineCodeTextColor)
               && Eq(CodeBlockBackground, other.CodeBlockBackground)
               && Eq(ComposerBackground, other.ComposerBackground)
               && Eq(AccentColor, other.AccentColor);
    }

    private static bool Eq(string? a, string? b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

public sealed record ChatAppearancePreset(
    string Id,
    string DisplayName,
    string Subtitle,
    ChatAppearanceSettings Settings);

public sealed record ChatBoldWeightOption(
    ChatBoldWeight Weight,
    string DisplayName,
    string Subtitle);

// Preset warna View Chat buatan user yang disimpan persisten di data/settings.json
public sealed class CustomChatAppearancePreset
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ChatAppearanceSettings Settings { get; set; } = ChatAppearanceCatalog.CreateDefault();
}

// Katalog preset warna View Chat, opsi ketebalan teks Bold, serta validasi & normalisasi hex
public static class ChatAppearanceCatalog
{
    public const string DefaultPresetId = "oled";
    public const string CustomPresetId = "custom";

    public static IReadOnlyList<ChatBoldWeightOption> BoldWeightOptions { get; } =
    [
        new(ChatBoldWeight.Medium, "Medium (500)", "Subtle emphasis"),
        new(ChatBoldWeight.SemiBold, "SemiBold (600)", "Balanced emphasis"),
        new(ChatBoldWeight.Bold, "Bold (700)", "Default strong emphasis"),
        new(ChatBoldWeight.ExtraBold, "ExtraBold (800)", "Maximum contrast emphasis")
    ];

    public static IReadOnlyList<ChatAppearancePreset> BuiltInPresets { get; } =
    [
        new(
            "oled",
            "Antigravity OLED",
            "Pure black default",
            new ChatAppearanceSettings
            {
                PresetId = "oled",
                CanvasBackground = "#000000",
                UserBubbleBackground = "#16161a",
                UserBubbleBorder = "#24242a",
                UserTextColor = "#f3f4f6",
                AssistantTextColor = "#e5e7eb",
                BoldTextColor = "#f3f4f6",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#181820",
                InlineCodeTextColor = "#93c5fd",
                CodeBlockBackground = "#0d0d10",
                ComposerBackground = "#121215",
                AccentColor = "#60a5fa"
            }),
        new(
            "cloudflare",
            "Cloudflare Dark",
            "Signature orange & slate",
            new ChatAppearanceSettings
            {
                PresetId = "cloudflare",
                CanvasBackground = "#0d0f12",
                UserBubbleBackground = "#181c22",
                UserBubbleBorder = "#332920",
                UserTextColor = "#f8fafc",
                AssistantTextColor = "#e2e8f0",
                BoldTextColor = "#fb923c",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#1e1a16",
                InlineCodeTextColor = "#fdba74",
                CodeBlockBackground = "#12151a",
                ComposerBackground = "#151920",
                AccentColor = "#f38020"
            }),
        new(
            "cloudflare-v2",
            "Cloudflare Dark v2",
            "Warm amber & orange pills",
            new ChatAppearanceSettings
            {
                PresetId = "cloudflare-v2",
                CanvasBackground = "#0b1117",
                ComposerBackground = "#151c24",
                UserBubbleBackground = "#1c2733",
                UserBubbleBorder = "#3a2a1a",
                UserTextColor = "#f3f4f6",
                AssistantTextColor = "#e5e7eb",
                BoldTextColor = "#fde68a",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#2a1a0e",
                InlineCodeTextColor = "#f6821f",
                CodeBlockBackground = "#0d1117",
                AccentColor = "#60a5fa"
            }),
        new(
            "charcoal",
            "Soft Charcoal",
            "Low-glare neutral dark",
            new ChatAppearanceSettings
            {
                PresetId = "charcoal",
                CanvasBackground = "#141418",
                UserBubbleBackground = "#202028",
                UserBubbleBorder = "#31313c",
                UserTextColor = "#f4f4f5",
                AssistantTextColor = "#e4e4e7",
                BoldTextColor = "#ffffff",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#22222c",
                InlineCodeTextColor = "#7dd3fc",
                CodeBlockBackground = "#1b1b22",
                ComposerBackground = "#1c1c23",
                AccentColor = "#38bdf8"
            }),
        new(
            "midnight",
            "Midnight Navy",
            "Deep cool blue slate",
            new ChatAppearanceSettings
            {
                PresetId = "midnight",
                CanvasBackground = "#070b14",
                UserBubbleBackground = "#111a2e",
                UserBubbleBorder = "#223254",
                UserTextColor = "#f1f5f9",
                AssistantTextColor = "#dbe4f0",
                BoldTextColor = "#93c5fd",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#121e36",
                InlineCodeTextColor = "#60a5fa",
                CodeBlockBackground = "#0c1322",
                ComposerBackground = "#0e1628",
                AccentColor = "#60a5fa"
            }),
        new(
            "tokyo-night",
            "Tokyo Night",
            "Indigo & lavender accents",
            new ChatAppearanceSettings
            {
                PresetId = "tokyo-night",
                CanvasBackground = "#1a1b26",
                UserBubbleBackground = "#24283b",
                UserBubbleBorder = "#3b4261",
                UserTextColor = "#e0e7ff",
                AssistantTextColor = "#c0caf5",
                BoldTextColor = "#f7768e",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#292e42",
                InlineCodeTextColor = "#7dcfff",
                CodeBlockBackground = "#16161e",
                ComposerBackground = "#1f2335",
                AccentColor = "#bb9af7"
            }),
        new(
            "emerald",
            "Emerald Slate",
            "Muted forest & mint",
            new ChatAppearanceSettings
            {
                PresetId = "emerald",
                CanvasBackground = "#07100d",
                UserBubbleBackground = "#10201a",
                UserBubbleBorder = "#1f3d32",
                UserTextColor = "#ecfdf5",
                AssistantTextColor = "#d1fae5",
                BoldTextColor = "#6ee7b7",
                BoldWeight = ChatBoldWeight.Bold,
                InlineCodeBackground = "#11241d",
                InlineCodeTextColor = "#5eead4",
                CodeBlockBackground = "#0b1713",
                ComposerBackground = "#0d1b16",
                AccentColor = "#34d399"
            }),
        new(
            "warm-espresso",
            "Warm Espresso",
            "Soft amber reading mode",
            new ChatAppearanceSettings
            {
                PresetId = "warm-espresso",
                CanvasBackground = "#120e0b",
                UserBubbleBackground = "#211914",
                UserBubbleBorder = "#3a2b22",
                UserTextColor = "#fef3c7",
                AssistantTextColor = "#e7ddd3",
                BoldTextColor = "#fde68a",
                BoldWeight = ChatBoldWeight.SemiBold,
                InlineCodeBackground = "#241b15",
                InlineCodeTextColor = "#fdba74",
                CodeBlockBackground = "#18130f",
                ComposerBackground = "#1b1511",
                AccentColor = "#fbbf24"
            })
    ];

    public static ChatAppearanceSettings CreateDefault() => BuiltInPresets[0].Settings.Clone();

    public static ChatAppearancePreset? ResolvePreset(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return null;
        var trimmed = presetId.Trim();
        return BuiltInPresets.FirstOrDefault(p => p.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static ChatBoldWeight NormalizeBoldWeight(ChatBoldWeight weight) => weight switch
    {
        ChatBoldWeight.Medium => ChatBoldWeight.Medium,
        ChatBoldWeight.SemiBold => ChatBoldWeight.SemiBold,
        ChatBoldWeight.Bold => ChatBoldWeight.Bold,
        ChatBoldWeight.ExtraBold => ChatBoldWeight.ExtraBold,
        _ => ChatBoldWeight.Bold
    };

    public static bool TryNormalizeHex(string? raw, out string normalizedHex)
    {
        normalizedHex = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 3 && AllHex(trimmed))
        {
            normalizedHex = $"#{char.ToLowerInvariant(trimmed[0])}{char.ToLowerInvariant(trimmed[0])}" +
                            $"{char.ToLowerInvariant(trimmed[1])}{char.ToLowerInvariant(trimmed[1])}" +
                            $"{char.ToLowerInvariant(trimmed[2])}{char.ToLowerInvariant(trimmed[2])}";
            return true;
        }

        if (trimmed.Length == 6 && AllHex(trimmed))
        {
            normalizedHex = "#" + trimmed.ToLowerInvariant();
            return true;
        }

        return false;
    }

    public static ChatAppearanceSettings Normalize(ChatAppearanceSettings? source)
        => Normalize(source, customPresets: null);

    public static ChatAppearanceSettings Normalize(
        ChatAppearanceSettings? source,
        IReadOnlyList<CustomChatAppearancePreset>? customPresets)
    {
        var d = CreateDefault();
        if (source is null) return d;

        var normalized = new ChatAppearanceSettings
        {
            CanvasBackground = NormalizeHexOrFallback(source.CanvasBackground, d.CanvasBackground),
            UserBubbleBackground = NormalizeHexOrFallback(source.UserBubbleBackground, d.UserBubbleBackground),
            UserBubbleBorder = NormalizeHexOrFallback(source.UserBubbleBorder, d.UserBubbleBorder),
            UserTextColor = NormalizeHexOrFallback(source.UserTextColor, d.UserTextColor),
            AssistantTextColor = NormalizeHexOrFallback(source.AssistantTextColor, d.AssistantTextColor),
            BoldTextColor = NormalizeHexOrFallback(source.BoldTextColor, d.BoldTextColor),
            BoldWeight = NormalizeBoldWeight(source.BoldWeight),
            InlineCodeBackground = NormalizeHexOrFallback(source.InlineCodeBackground, d.InlineCodeBackground),
            InlineCodeTextColor = NormalizeHexOrFallback(source.InlineCodeTextColor, d.InlineCodeTextColor),
            CodeBlockBackground = NormalizeHexOrFallback(source.CodeBlockBackground, d.CodeBlockBackground),
            ComposerBackground = NormalizeHexOrFallback(source.ComposerBackground, d.ComposerBackground),
            AccentColor = NormalizeHexOrFallback(source.AccentColor, d.AccentColor)
        };

        var matchedBuiltIn = BuiltInPresets.FirstOrDefault(p => p.Settings.ColorsAndWeightEqual(normalized));
        if (matchedBuiltIn is not null)
        {
            normalized.PresetId = matchedBuiltIn.Id;
            return normalized;
        }

        if (customPresets is not null)
        {
            var matchedCustom = customPresets.FirstOrDefault(p => p.Settings.ColorsAndWeightEqual(normalized));
            if (matchedCustom is not null && !string.IsNullOrWhiteSpace(matchedCustom.Id))
            {
                normalized.PresetId = matchedCustom.Id;
                return normalized;
            }
        }

        normalized.PresetId = CustomPresetId;
        return normalized;
    }

    public static List<CustomChatAppearancePreset> NormalizeCustomPresets(IEnumerable<CustomChatAppearancePreset>? raw)
    {
        var result = new List<CustomChatAppearancePreset>();
        if (raw is null) return result;

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in raw)
        {
            if (item is null) continue;
            var name = SanitizePresetName(item.Name);
            if (string.IsNullOrWhiteSpace(name) || !usedNames.Add(name)) continue;

            var id = (item.Id ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(id) ||
                !id.StartsWith("user-", StringComparison.OrdinalIgnoreCase) ||
                !usedIds.Add(id))
            {
                do
                {
                    id = $"user-{Guid.NewGuid():N}"[..13];
                }
                while (!usedIds.Add(id));
            }

            var normSettings = Normalize(item.Settings, customPresets: null);
            normSettings.PresetId = id;
            result.Add(new CustomChatAppearancePreset
            {
                Id = id,
                Name = name,
                Settings = normSettings
            });
        }

        return result;
    }

    public static (CustomChatAppearancePreset Saved, bool UpdatedExisting) UpsertCustomPreset(
        List<CustomChatAppearancePreset> existing,
        string rawName,
        ChatAppearanceSettings currentSettings)
    {
        var name = SanitizePresetName(rawName);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Preset name cannot be empty.", nameof(rawName));
        }

        var normalized = Normalize(currentSettings, customPresets: null);
        var match = existing.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            normalized.PresetId = match.Id;
            match.Name = name;
            match.Settings = normalized;
            return (match, true);
        }

        var usedIds = new HashSet<string>(existing.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        string id;
        do
        {
            id = $"user-{Guid.NewGuid():N}"[..13];
        }
        while (!usedIds.Add(id));

        normalized.PresetId = id;
        var created = new CustomChatAppearancePreset
        {
            Id = id,
            Name = name,
            Settings = normalized
        };
        existing.Add(created);
        return (created, false);
    }

    private static string SanitizePresetName(string? rawName)
    {
        var trimmed = (rawName ?? string.Empty).Trim();
        return trimmed.Length > 36 ? trimmed[..36].TrimEnd() : trimmed;
    }

    public static bool IsDefault(ChatAppearanceSettings? settings)
    {
        var normalized = Normalize(settings);
        return BuiltInPresets[0].Settings.ColorsAndWeightEqual(normalized);
    }

    public static string BuildSignature(ChatAppearanceSettings settings)
    {
        return string.Join('|',
            settings.PresetId,
            settings.CanvasBackground,
            settings.UserBubbleBackground,
            settings.UserBubbleBorder,
            settings.UserTextColor,
            settings.AssistantTextColor,
            settings.BoldTextColor,
            (int)settings.BoldWeight,
            settings.InlineCodeBackground,
            settings.InlineCodeTextColor,
            settings.CodeBlockBackground,
            settings.ComposerBackground,
            settings.AccentColor);
    }

    private static string NormalizeHexOrFallback(string? raw, string fallback)
        => TryNormalizeHex(raw, out var hex) ? hex : fallback;

    private static bool AllHex(string s)
    {
        foreach (var ch in s)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }
}
