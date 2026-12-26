using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Pengelola mode warna ikon dinamis: beralih antara monokrom dan berwarna semantik secara live tanpa restart
public static class AppIconThemeManager
{
    private static readonly ConcurrentDictionary<string, IBrush> SemanticBrushCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static IconColorMode _lastUiMode = IconColorMode.Default;

    public static IconColorMode CurrentMode { get; private set; } = IconColorMode.Default;
    public static bool IsColorfulEnabled => CurrentMode == IconColorMode.Colorful;

    public static event Action<IconColorMode>? ModeChanged;

    public static void ApplyMode(IconColorMode mode)
    {
        var normalized = IconColorModeCatalog.Normalize(mode);
        CurrentMode = normalized;

        void ApplyOnUiThread()
        {
            var latestMode = CurrentMode;
            var changed = _lastUiMode != latestMode;
            _lastUiMode = latestMode;

            if (changed)
            {
                ModeChanged?.Invoke(latestMode);
            }
        }

        // Pastikan event ModeChanged selalu dipancarkan di UI thread
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyOnUiThread);
        }
    }

    public static IBrush? ResolveSemanticBrush(string? iconName)
    {
        if (!IconColorModeCatalog.TryGetSemanticColorHex(iconName, out var hex))
        {
            return null;
        }

        return SemanticBrushCache.GetOrAdd(hex, h => new ImmutableSolidColorBrush(Color.Parse(h)));
    }
}
