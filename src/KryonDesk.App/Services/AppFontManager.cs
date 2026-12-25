using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Pengelola font aplikasi dinamis: mengganti resource AppMonoFont secara live tanpa restart
public static class AppFontManager
{
    public const string ResourceKey = "AppMonoFont";
    private const string EmbeddedFontsPrefix = "avares://KryonDesk/Assets/Fonts#";

    private static readonly ConcurrentDictionary<string, FontFamily> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static string _lastUiFamilyName = AppFontCatalog.DefaultFamilyName;
    private static double _lastUiChatFontSize = AppFontCatalog.DefaultChatFontSize;

    public static string CurrentFamilyName { get; private set; } = AppFontCatalog.DefaultFamilyName;
    public static FontFamily CurrentFontFamily { get; private set; } = GetFontFamily(AppFontCatalog.DefaultFamilyName);
    public static double CurrentChatFontSize { get; private set; } = AppFontCatalog.DefaultChatFontSize;

    public static event Action<FontFamily>? FontChanged;
    public static event Action<double>? ChatFontSizeChanged;

    public static FontFamily GetFontFamily(string? familyName)
    {
        var normalized = AppFontCatalog.NormalizeFamilyName(familyName);
        return Cache.GetOrAdd(normalized, name => new FontFamily($"{EmbeddedFontsPrefix}{name}"));
    }

    public static FontFamily ApplyFont(string? familyName)
    {
        var normalized = AppFontCatalog.NormalizeFamilyName(familyName);
        var font = GetFontFamily(normalized);

        CurrentFamilyName = normalized;
        CurrentFontFamily = font;

        void ApplyOnUiThread()
        {
            var latestName = CurrentFamilyName;
            var latestFont = CurrentFontFamily;
            var changed = !string.Equals(_lastUiFamilyName, latestName, StringComparison.OrdinalIgnoreCase);
            _lastUiFamilyName = latestName;

            if (Application.Current is { } app)
            {
                app.Resources[ResourceKey] = latestFont;
            }

            if (changed)
            {
                FontChanged?.Invoke(latestFont);
            }
        }

        // Pastikan mutasi Application.Current.Resources dan event FontChanged selalu berjalan di UI thread
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyOnUiThread);
        }

        return font;
    }

    public static double ApplyChatFontSize(double size)
    {
        var normalized = AppFontCatalog.NormalizeChatFontSize(size);
        CurrentChatFontSize = normalized;

        void ApplyOnUiThread()
        {
            var latest = CurrentChatFontSize;
            var changed = Math.Abs(_lastUiChatFontSize - latest) > 0.001;
            _lastUiChatFontSize = latest;

            if (changed)
            {
                ChatFontSizeChanged?.Invoke(latest);
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyOnUiThread);
        }

        return normalized;
    }
}
