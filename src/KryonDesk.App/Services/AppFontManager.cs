using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Pengelola font aplikasi dinamis: mengganti resource AppMonoFont secara live tanpa restart
public static class AppFontManager
{
    public const string ResourceKey = "AppMonoFont";
    private const string EmbeddedFontsPrefix = "avares://KryonDesk/Assets/Fonts#";

    private static readonly ConcurrentDictionary<string, FontFamily> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static string CurrentFamilyName { get; private set; } = AppFontCatalog.DefaultFamilyName;
    public static FontFamily CurrentFontFamily { get; private set; } = GetFontFamily(AppFontCatalog.DefaultFamilyName);

    public static event Action<FontFamily>? FontChanged;

    public static FontFamily GetFontFamily(string? familyName)
    {
        var normalized = AppFontCatalog.NormalizeFamilyName(familyName);
        return Cache.GetOrAdd(normalized, name => new FontFamily($"{EmbeddedFontsPrefix}{name}"));
    }

    public static FontFamily ApplyFont(string? familyName)
    {
        var normalized = AppFontCatalog.NormalizeFamilyName(familyName);
        var font = GetFontFamily(normalized);
        var changed = !string.Equals(CurrentFamilyName, normalized, StringComparison.OrdinalIgnoreCase);

        CurrentFamilyName = normalized;
        CurrentFontFamily = font;

        if (Application.Current is { } app)
        {
            app.Resources[ResourceKey] = font;
        }

        if (changed)
        {
            FontChanged?.Invoke(font);
        }

        return font;
    }
}
