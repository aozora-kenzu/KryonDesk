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
        new("chime-low", "Chime Low", "Warm low-tone chime", "chime-low.wav"),
        new("chime-pentatonic", "Chime Pentatonic", "Melodic pentatonic chime", "chime-pentatonic.wav"),
        new("complete", "Complete", "Task completion chime", "complete.wav"),
        new("complete-sparkle", "Complete Sparkle", "Bright sparkling completion chime", "complete-sparkle.wav"),
        new("complete-warm", "Complete Warm", "Warm soft completion tone", "complete-warm.wav"),
        new("gentle-ding", "Gentle Ding", "Soft gentle notification ding", "gentle-ding.wav"),
        new("glass-bell", "Glass Bell", "Clear resonant glass bell", "glass-bell.wav"),
        new("marimba", "Marimba", "Classic marimba chime", "marimba.wav"),
        new("marimba-bounce", "Marimba Bounce", "Playful bouncing marimba notes", "marimba-bounce.wav"),
        new("marimba-soft", "Marimba Soft", "Mellow soft marimba tone", "marimba-soft.wav"),
        new("needs-input", "Needs Input", "Prompt attention chime", "needs-input.wav"),
        new("soft-chime", "Soft Chime", "Calm gentle chime", "soft-chime.wav"),
        new("soft-pop", "Soft Pop", "Smooth rounded pop", "soft-pop.wav"),
        new("water-drop", "Water Drop", "Clean water droplet plink", "water-drop.wav"),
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
