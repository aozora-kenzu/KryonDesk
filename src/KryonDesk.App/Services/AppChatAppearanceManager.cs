using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using KryonDesk.Core.Models;

namespace KryonDesk.App.Services;

// Pengelola warna & tipografi teks Bold khusus View Chat secara live tanpa restart
public static class AppChatAppearanceManager
{
    private static readonly ConcurrentDictionary<string, ImmutableSolidColorBrush> BrushCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static ChatAppearanceSettings _current = ChatAppearanceCatalog.CreateDefault();
    private static string _currentSignature = ChatAppearanceCatalog.BuildSignature(_current);
    private static string _lastUiSignature = _currentSignature;

    public static ChatAppearanceSettings Current => _current.Clone();
    public static string CurrentSignature => _currentSignature;
    public static FontWeight CurrentBoldFontWeight => ToAvaloniaFontWeight(_current.BoldWeight);

    public static IBrush CanvasBrush { get; private set; } = GetImmutableBrush(_current.CanvasBackground);
    public static IBrush UserBubbleBgBrush { get; private set; } = GetImmutableBrush(_current.UserBubbleBackground);
    public static IBrush UserBubbleBorderBrush { get; private set; } = GetImmutableBrush(_current.UserBubbleBorder);
    public static IBrush UserTextBrush { get; private set; } = GetImmutableBrush(_current.UserTextColor);
    public static IBrush AssistantTextBrush { get; private set; } = GetImmutableBrush(_current.AssistantTextColor);
    public static IBrush BoldTextBrush { get; private set; } = GetImmutableBrush(_current.BoldTextColor);
    public static IBrush InlineCodeBgBrush { get; private set; } = GetImmutableBrush(_current.InlineCodeBackground);
    public static IPen InlineCodeBorderPen { get; private set; } = BuildSubtleBorderPen(_current.InlineCodeBackground);
    public static IBrush InlineCodeTextBrush { get; private set; } = GetImmutableBrush(_current.InlineCodeTextColor);
    public static IBrush CodeBlockBgBrush { get; private set; } = GetImmutableBrush(_current.CodeBlockBackground);
    public static IBrush ComposerBgBrush { get; private set; } = GetImmutableBrush(_current.ComposerBackground);
    public static IBrush AccentBrush { get; private set; } = GetImmutableBrush(_current.AccentColor);
    public static IBrush HoverLinkBgBrush { get; private set; } = BuildSubtleAccentTint(_current.AccentColor);
    public static IPen HoverLinkUnderlinePen { get; private set; } = new ImmutablePen(GetImmutableBrush(_current.AccentColor, "#60a5fa"), 1.0);

    public static event Action<ChatAppearanceSettings>? AppearanceChanged;

    public static FontWeight ToAvaloniaFontWeight(ChatBoldWeight weight) => weight switch
    {
        ChatBoldWeight.Medium => FontWeight.Medium,
        ChatBoldWeight.SemiBold => FontWeight.SemiBold,
        ChatBoldWeight.Bold => FontWeight.Bold,
        ChatBoldWeight.ExtraBold => FontWeight.ExtraBold,
        _ => FontWeight.Bold
    };

    public static ImmutableSolidColorBrush GetImmutableBrush(string? hex, string fallback = "#f3f4f6")
    {
        var key = ChatAppearanceCatalog.TryNormalizeHex(hex, out var normalized) ? normalized : fallback;
        return BrushCache.GetOrAdd(key, h => new ImmutableSolidColorBrush(Color.Parse(h)));
    }

    public static ChatAppearanceSettings Apply(ChatAppearanceSettings? settings)
    {
        var normalized = ChatAppearanceCatalog.Normalize(settings);
        var signature = ChatAppearanceCatalog.BuildSignature(normalized);

        _current = normalized;
        _currentSignature = signature;

        CanvasBrush = GetImmutableBrush(normalized.CanvasBackground, "#000000");
        UserBubbleBgBrush = GetImmutableBrush(normalized.UserBubbleBackground, "#16161a");
        UserBubbleBorderBrush = GetImmutableBrush(normalized.UserBubbleBorder, "#24242a");
        UserTextBrush = GetImmutableBrush(normalized.UserTextColor, "#f3f4f6");
        AssistantTextBrush = GetImmutableBrush(normalized.AssistantTextColor, "#e5e7eb");
        BoldTextBrush = GetImmutableBrush(normalized.BoldTextColor, "#f3f4f6");
        InlineCodeBgBrush = GetImmutableBrush(normalized.InlineCodeBackground, "#181820");
        InlineCodeBorderPen = BuildSubtleBorderPen(normalized.InlineCodeBackground);
        InlineCodeTextBrush = GetImmutableBrush(normalized.InlineCodeTextColor, "#93c5fd");
        CodeBlockBgBrush = GetImmutableBrush(normalized.CodeBlockBackground, "#0d0d10");
        ComposerBgBrush = GetImmutableBrush(normalized.ComposerBackground, "#121215");
        AccentBrush = GetImmutableBrush(normalized.AccentColor, "#60a5fa");
        HoverLinkBgBrush = BuildSubtleAccentTint(normalized.AccentColor);
        HoverLinkUnderlinePen = new ImmutablePen(GetImmutableBrush(normalized.AccentColor, "#60a5fa"), 1.0);

        void ApplyOnUiThread()
        {
            var latest = _current;
            var latestSig = _currentSignature;
            var changed = !string.Equals(_lastUiSignature, latestSig, StringComparison.Ordinal);
            _lastUiSignature = latestSig;

            if (Application.Current is { } app)
            {
                app.Resources["ChatCanvasBrush"] = CanvasBrush;
                app.Resources["ChatUserBubbleBgBrush"] = UserBubbleBgBrush;
                app.Resources["ChatUserBubbleBorderBrush"] = UserBubbleBorderBrush;
                app.Resources["ChatUserTextBrush"] = UserTextBrush;
                app.Resources["ChatAssistantTextBrush"] = AssistantTextBrush;
                app.Resources["ChatBoldTextBrush"] = BoldTextBrush;
                app.Resources["ChatCodeBlockBgBrush"] = CodeBlockBgBrush;
                app.Resources["ChatComposerBgBrush"] = ComposerBgBrush;
                app.Resources["ChatAccentBrush"] = AccentBrush;
            }

            if (changed)
            {
                AppearanceChanged?.Invoke(latest.Clone());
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

        return normalized.Clone();
    }

    private static IBrush BuildSubtleAccentTint(string? accentHex)
    {
        if (!ChatAppearanceCatalog.TryNormalizeHex(accentHex, out var normalized))
        {
            return new ImmutableSolidColorBrush(Color.FromArgb(36, 96, 165, 250));
        }

        try
        {
            var c = Color.Parse(normalized);
            return new ImmutableSolidColorBrush(Color.FromArgb(36, c.R, c.G, c.B));
        }
        catch
        {
            return new ImmutableSolidColorBrush(Color.FromArgb(36, 96, 165, 250));
        }
    }

    private static IPen BuildSubtleBorderPen(string? bgHex)
    {
        if (!ChatAppearanceCatalog.TryNormalizeHex(bgHex, out var normalized))
        {
            return new ImmutablePen(GetImmutableBrush("#2a2a36"), 1);
        }

        try
        {
            var c = Color.Parse(normalized);
            var delta = (c.R + c.G + c.B) / 3 > 190 ? -24 : 20;
            var borderColor = Color.FromRgb(
                (byte)Math.Clamp(c.R + delta, 0, 255),
                (byte)Math.Clamp(c.G + delta, 0, 255),
                (byte)Math.Clamp(c.B + delta, 0, 255));
            return new ImmutablePen(new ImmutableSolidColorBrush(borderColor), 1);
        }
        catch
        {
            return new ImmutablePen(GetImmutableBrush("#2a2a36"), 1);
        }
    }
}
