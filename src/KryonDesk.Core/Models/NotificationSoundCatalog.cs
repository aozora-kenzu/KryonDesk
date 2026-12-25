namespace KryonDesk.Core.Models;

public sealed record NotificationSoundDefinition(
    string Id,
    string DisplayName,
    string Subtitle,
    string? AssetFileName,
    bool IsSystemDefault = false,
    bool IsCustom = false);

// Katalog preset suara notifikasi bawaan KryonDesk (seluruh preset tertanam di Assets/Sounds/)
public static class NotificationSoundCatalog
{
    public const string DefaultSoundId = "default";
    public const string SystemDefaultSoundId = "windows-default";
    public const string CustomSoundId = "custom";

    public static IReadOnlyList<NotificationSoundDefinition> BuiltInSounds { get; } =
    [
        new(DefaultSoundId, "Default Chime", "KryonDesk original chime", "notification.wav"),
        new("soft-glass", "Soft Glass", "Gentle two-tone glass chime", "soft-glass.wav"),
        new("crystal-ping", "Crystal Ping", "Crisp short ping", "crystal-ping.wav"),
        new("warm-marimba", "Warm Marimba", "Soft warm dual-note", "warm-marimba.wav"),
        new("subtle-pop", "Subtle Pop", "Ultra-short minimal pop", "subtle-pop.wav"),
        new("digital-pulse", "Digital Pulse", "Clean modern synth pulse", "digital-pulse.wav"),
        new(SystemDefaultSoundId, "Windows System Default", "System notification sound", null, IsSystemDefault: true),
        new(CustomSoundId, "Custom WAV File", "Portable file in data/sounds/", null, IsCustom: true)
    ];

    public static NotificationSoundDefinition Resolve(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var trimmed = id.Trim();
            foreach (var item in BuiltInSounds)
            {
                if (item.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        return BuiltInSounds[0];
    }

    public static string NormalizeId(string? id) => Resolve(id).Id;
}
