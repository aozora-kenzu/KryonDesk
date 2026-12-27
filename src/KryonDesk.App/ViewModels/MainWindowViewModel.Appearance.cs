using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.App.Services;
using KryonDesk.Core.Models;

namespace KryonDesk.App.ViewModels;

public sealed partial class ChatAppearancePresetViewModel : ObservableObject
{
    public ChatAppearancePreset Preset { get; }

    [ObservableProperty] private bool _isSelected;

    public string Id => Preset.Id;
    public string DisplayName => Preset.DisplayName;
    public string Subtitle => Preset.Subtitle;
    public bool IsCustomPreset { get; }

    public IBrush CanvasSwatchBrush { get; }
    public IBrush BubbleSwatchBrush { get; }
    public IBrush BoldSwatchBrush { get; }
    public IBrush AccentSwatchBrush { get; }

    private static readonly ImmutableSolidColorBrush SelectedBg = new(Color.Parse("#1a2235"));
    private static readonly ImmutableSolidColorBrush UnselectedBg = new(Color.Parse("#121217"));
    private static readonly ImmutableSolidColorBrush SelectedBorder = new(Color.Parse("#3b82f6"));
    private static readonly ImmutableSolidColorBrush UnselectedBorder = new(Color.Parse("#24242a"));

    public IBrush CardBackground => IsSelected ? SelectedBg : UnselectedBg;
    public IBrush CardBorderBrush => IsSelected ? SelectedBorder : UnselectedBorder;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(CardBackground));
        OnPropertyChanged(nameof(CardBorderBrush));
    }

    public ChatAppearancePresetViewModel(ChatAppearancePreset preset)
        : this(preset, isCustomPreset: false)
    {
    }

    public ChatAppearancePresetViewModel(CustomChatAppearancePreset custom)
        : this(new ChatAppearancePreset(custom.Id, custom.Name, "Custom preset", custom.Settings.Clone()), isCustomPreset: true)
    {
    }

    private ChatAppearancePresetViewModel(ChatAppearancePreset preset, bool isCustomPreset)
    {
        Preset = preset;
        IsCustomPreset = isCustomPreset;
        CanvasSwatchBrush = AppChatAppearanceManager.GetImmutableBrush(preset.Settings.CanvasBackground, "#000000");
        BubbleSwatchBrush = AppChatAppearanceManager.GetImmutableBrush(preset.Settings.UserBubbleBackground, "#16161a");
        BoldSwatchBrush = AppChatAppearanceManager.GetImmutableBrush(preset.Settings.BoldTextColor, "#f3f4f6");
        AccentSwatchBrush = AppChatAppearanceManager.GetImmutableBrush(preset.Settings.AccentColor, "#60a5fa");
    }
}

public sealed class ChatBoldWeightOptionViewModel
{
    public ChatBoldWeightOption Option { get; }
    public ChatBoldWeight Weight => Option.Weight;
    public string DisplayName => Option.DisplayName;
    public string Subtitle => Option.Subtitle;
    public FontWeight PreviewFontWeight => AppChatAppearanceManager.ToAvaloniaFontWeight(Option.Weight);

    public ChatBoldWeightOptionViewModel(ChatBoldWeightOption option)
    {
        Option = option;
    }

    public override string ToString() => DisplayName;
}

public sealed class ChatColorSwatchViewModel
{
    public string Hex { get; }
    public IBrush Brush { get; }

    public ChatColorSwatchViewModel(string hex)
    {
        Hex = hex;
        Brush = AppChatAppearanceManager.GetImmutableBrush(hex);
    }
}

public sealed partial class ChatColorFieldViewModel : ObservableObject
{
    private readonly Action<string, string> _onValidColorChanged;
    private bool _suppressNotify;

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }
    public IReadOnlyList<ChatColorSwatchViewModel> QuickSwatches { get; }

    [ObservableProperty] private string _hexText = string.Empty;
    [ObservableProperty] private bool _isInvalidHex;
    [ObservableProperty] private IBrush _previewBrush;

    public ChatColorFieldViewModel(
        string key,
        string label,
        string description,
        string initialHex,
        IReadOnlyList<string> swatches,
        Action<string, string> onValidColorChanged)
    {
        Key = key;
        Label = label;
        Description = description;
        _onValidColorChanged = onValidColorChanged;
        QuickSwatches = [.. swatches.Select(h => new ChatColorSwatchViewModel(h))];
        _hexText = initialHex;
        _previewBrush = AppChatAppearanceManager.GetImmutableBrush(initialHex);
    }

    public void SetHexSilently(string hex)
    {
        _suppressNotify = true;
        try
        {
            HexText = hex;
            IsInvalidHex = false;
            PreviewBrush = AppChatAppearanceManager.GetImmutableBrush(hex);
        }
        finally
        {
            _suppressNotify = false;
        }
    }

    partial void OnHexTextChanged(string value)
    {
        if (_suppressNotify) return;
        if (ChatAppearanceCatalog.TryNormalizeHex(value, out var normalized))
        {
            IsInvalidHex = false;
            PreviewBrush = AppChatAppearanceManager.GetImmutableBrush(normalized);
            _onValidColorChanged(Key, normalized);
        }
        else
        {
            IsInvalidHex = !string.IsNullOrWhiteSpace(value);
        }
    }

    [RelayCommand]
    private void PickSwatch(ChatColorSwatchViewModel? swatch)
    {
        if (swatch is null) return;
        HexText = swatch.Hex;
    }
}

// Partial class khusus tab Settings -> Appearance (warna View Chat live, ketebalan & warna teks Bold, font & ikon)
public sealed partial class MainWindowViewModel
{
    private bool _suppressChatAppearancePersist;
    private ChatAppearanceSettings _chatAppearance = ChatAppearanceCatalog.CreateDefault();

    public ObservableCollection<ChatAppearancePresetViewModel> ChatAppearancePresets { get; } = [];
    public ObservableCollection<ChatBoldWeightOptionViewModel> AvailableBoldWeights { get; } = [];
    public ObservableCollection<ChatColorFieldViewModel> ChatColorFields { get; } = [];

    [ObservableProperty] private ChatBoldWeightOptionViewModel? _selectedBoldWeightOption;
    [ObservableProperty] private string _newChatPresetName = string.Empty;

    public string ActiveChatPresetLabel
    {
        get
        {
            var matched = ChatAppearanceCatalog.ResolvePreset(_chatAppearance.PresetId);
            if (matched is not null) return matched.DisplayName;
            var custom = _settings.CustomChatPresets.FirstOrDefault(p =>
                p.Id.Equals(_chatAppearance.PresetId, StringComparison.OrdinalIgnoreCase));
            return custom is not null ? custom.Name : "Custom";
        }
    }

    public bool IsCustomChatAppearance => !ChatAppearanceCatalog.IsDefault(_chatAppearance);

    public IBrush PreviewChatCanvasBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.CanvasBackground, "#000000");
    public IBrush PreviewUserBubbleBgBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.UserBubbleBackground, "#16161a");
    public IBrush PreviewUserBubbleBorderBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.UserBubbleBorder, "#24242a");
    public IBrush PreviewUserTextBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.UserTextColor, "#f3f4f6");
    public IBrush PreviewAssistantTextBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.AssistantTextColor, "#e5e7eb");
    public IBrush PreviewBoldTextBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.BoldTextColor, "#f3f4f6");
    public FontWeight PreviewBoldFontWeight => AppChatAppearanceManager.ToAvaloniaFontWeight(_chatAppearance.BoldWeight);
    public IBrush PreviewInlineCodeBgBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.InlineCodeBackground, "#181820");
    public IBrush PreviewInlineCodeTextBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.InlineCodeTextColor, "#93c5fd");
    public IBrush PreviewCodeBlockBgBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.CodeBlockBackground, "#0d0d10");
    public IBrush PreviewComposerBgBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.ComposerBackground, "#121215");
    public IBrush PreviewAccentBrush => AppChatAppearanceManager.GetImmutableBrush(_chatAppearance.AccentColor, "#60a5fa");

    private void InitializeChatAppearanceFromSettings()
    {
        _suppressChatAppearancePersist = true;
        try
        {
            _settings.CustomChatPresets = ChatAppearanceCatalog.NormalizeCustomPresets(_settings.CustomChatPresets);
            RebuildChatAppearancePresets();

            AvailableBoldWeights.Clear();
            foreach (var opt in ChatAppearanceCatalog.BoldWeightOptions)
            {
                AvailableBoldWeights.Add(new ChatBoldWeightOptionViewModel(opt));
            }

            _chatAppearance = ChatAppearanceCatalog.Normalize(_settings.ChatAppearance, _settings.CustomChatPresets);
            _settings.ChatAppearance = _chatAppearance.Clone();
            RebuildChatColorFields();
            SyncChatAppearanceSelectionsAndPreview();
            AppChatAppearanceManager.Apply(_chatAppearance);
        }
        finally
        {
            _suppressChatAppearancePersist = false;
        }
    }

    private void RebuildChatAppearancePresets()
    {
        ChatAppearancePresets.Clear();
        foreach (var preset in ChatAppearanceCatalog.BuiltInPresets)
        {
            ChatAppearancePresets.Add(new ChatAppearancePresetViewModel(preset));
        }
        foreach (var custom in _settings.CustomChatPresets)
        {
            ChatAppearancePresets.Add(new ChatAppearancePresetViewModel(custom));
        }
    }

    private void RebuildChatColorFields()
    {
        ChatColorFields.Clear();
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.CanvasBackground),
            "Chat Canvas Background",
            "Main background behind messages",
            _chatAppearance.CanvasBackground,
            ["#000000", "#0a0a0d", "#141418", "#070b14", "#1a1b26", "#07100d"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.ComposerBackground),
            "Composer Background",
            "Floating message input box",
            _chatAppearance.ComposerBackground,
            ["#121215", "#1c1c23", "#0e1628", "#1f2335", "#0d1b16", "#1b1511"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.UserBubbleBackground),
            "User Bubble Background",
            "Your prompt bubble fill",
            _chatAppearance.UserBubbleBackground,
            ["#16161a", "#202028", "#111a2e", "#24283b", "#10201a", "#211914"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.UserBubbleBorder),
            "User Bubble Border",
            "Outline around your prompt bubble",
            _chatAppearance.UserBubbleBorder,
            ["#24242a", "#31313c", "#223254", "#3b4261", "#1f3d32", "#3a2b22"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.UserTextColor),
            "User Text Color",
            "Text inside your prompt bubble",
            _chatAppearance.UserTextColor,
            ["#f3f4f6", "#ffffff", "#dbeafe", "#d1fae5", "#fef3c7", "#e0e7ff"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.AssistantTextColor),
            "Assistant Text Color",
            "Main reply prose color",
            _chatAppearance.AssistantTextColor,
            ["#e5e7eb", "#d4d4d8", "#f3f4f6", "#dbe4f0", "#c0caf5", "#e7ddd3"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.BoldTextColor),
            "Bold Text Color",
            "Color for **bold** & headings",
            _chatAppearance.BoldTextColor,
            ["#f3f4f6", "#ffffff", "#fb923c", "#93c5fd", "#fde68a", "#6ee7b7"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.AccentColor),
            "Accent / Links Color",
            "Links and local file references",
            _chatAppearance.AccentColor,
            ["#60a5fa", "#f38020", "#38bdf8", "#a78bfa", "#34d399", "#fbbf24"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.InlineCodeBackground),
            "Inline Code Pill",
            "Background of `inline` pills",
            _chatAppearance.InlineCodeBackground,
            ["#181820", "#22222c", "#121e36", "#292e42", "#11241d", "#241b15"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.InlineCodeTextColor),
            "Inline Code Text",
            "Text color inside `inline` pills",
            _chatAppearance.InlineCodeTextColor,
            ["#93c5fd", "#7dd3fc", "#6ee7b7", "#c4b5fd", "#fdba74", "#f9a8d4"],
            OnChatColorFieldChanged));
        ChatColorFields.Add(new ChatColorFieldViewModel(
            nameof(ChatAppearanceSettings.CodeBlockBackground),
            "Code Block Background",
            "Surface behind fenced code blocks",
            _chatAppearance.CodeBlockBackground,
            ["#0d0d10", "#1b1b22", "#0c1322", "#16161e", "#0b1713", "#18130f"],
            OnChatColorFieldChanged));
    }

    private void OnChatColorFieldChanged(string key, string normalizedHex)
    {
        switch (key)
        {
            case nameof(ChatAppearanceSettings.CanvasBackground): _chatAppearance.CanvasBackground = normalizedHex; break;
            case nameof(ChatAppearanceSettings.UserBubbleBackground): _chatAppearance.UserBubbleBackground = normalizedHex; break;
            case nameof(ChatAppearanceSettings.UserBubbleBorder): _chatAppearance.UserBubbleBorder = normalizedHex; break;
            case nameof(ChatAppearanceSettings.UserTextColor): _chatAppearance.UserTextColor = normalizedHex; break;
            case nameof(ChatAppearanceSettings.AssistantTextColor): _chatAppearance.AssistantTextColor = normalizedHex; break;
            case nameof(ChatAppearanceSettings.BoldTextColor): _chatAppearance.BoldTextColor = normalizedHex; break;
            case nameof(ChatAppearanceSettings.InlineCodeBackground): _chatAppearance.InlineCodeBackground = normalizedHex; break;
            case nameof(ChatAppearanceSettings.InlineCodeTextColor): _chatAppearance.InlineCodeTextColor = normalizedHex; break;
            case nameof(ChatAppearanceSettings.CodeBlockBackground): _chatAppearance.CodeBlockBackground = normalizedHex; break;
            case nameof(ChatAppearanceSettings.ComposerBackground): _chatAppearance.ComposerBackground = normalizedHex; break;
            case nameof(ChatAppearanceSettings.AccentColor): _chatAppearance.AccentColor = normalizedHex; break;
            default: return;
        }

        ApplyAndPersistChatAppearance();
    }

    partial void OnSelectedBoldWeightOptionChanged(ChatBoldWeightOptionViewModel? value)
    {
        if (value is null || _suppressChatAppearancePersist) return;
        _chatAppearance.BoldWeight = value.Weight;
        ApplyAndPersistChatAppearance();
    }

    [RelayCommand]
    private void SelectChatAppearancePreset(ChatAppearancePresetViewModel? preset)
    {
        if (preset is null) return;
        _chatAppearance = preset.Preset.Settings.Clone();
        NewChatPresetName = preset.IsCustomPreset ? preset.DisplayName : string.Empty;
        SyncChatColorFieldsFromModel();
        ApplyAndPersistChatAppearance();
    }

    [RelayCommand]
    private void SaveCustomChatPreset()
    {
        if (ChatColorFields.Any(f => f.IsInvalidHex))
        {
            ShowToast("Fix invalid hex color values before saving preset.", "warn");
            return;
        }

        var name = (NewChatPresetName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowToast("Enter a name for your custom preset.", "warn");
            return;
        }

        var (saved, updated) = ChatAppearanceCatalog.UpsertCustomPreset(_settings.CustomChatPresets, name, _chatAppearance);
        _chatAppearance = saved.Settings.Clone();
        _chatAppearance.PresetId = saved.Id;

        RebuildChatAppearancePresets();
        SyncChatColorFieldsFromModel();
        SyncChatAppearanceSelectionsAndPreview();
        AppChatAppearanceManager.Apply(_chatAppearance);
        _settings.ChatAppearance = _chatAppearance.Clone();
        _store.SaveSettings(_settings);
        NewChatPresetName = string.Empty;

        ShowToast(updated ? $"Updated preset '{saved.Name}'." : $"Saved preset '{saved.Name}'.", "success");
    }

    [RelayCommand]
    private void DeleteCustomChatPreset(ChatAppearancePresetViewModel? preset)
    {
        if (preset is not { IsCustomPreset: true }) return;
        var removed = _settings.CustomChatPresets.RemoveAll(p =>
            p.Id.Equals(preset.Id, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        if (string.Equals((NewChatPresetName ?? string.Empty).Trim(), preset.DisplayName, StringComparison.OrdinalIgnoreCase))
        {
            NewChatPresetName = string.Empty;
        }

        RebuildChatAppearancePresets();
        ApplyAndPersistChatAppearance();
        ShowToast($"Deleted preset '{preset.DisplayName}'.", "info");
    }

    [RelayCommand]
    private void ResetChatAppearance()
    {
        _chatAppearance = ChatAppearanceCatalog.CreateDefault();
        SyncChatColorFieldsFromModel();
        ApplyAndPersistChatAppearance();
        ShowToast("Chat View colors reset to Antigravity OLED default.", "info");
    }

    private void SyncChatColorFieldsFromModel()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(ChatAppearanceSettings.CanvasBackground)] = _chatAppearance.CanvasBackground,
            [nameof(ChatAppearanceSettings.UserBubbleBackground)] = _chatAppearance.UserBubbleBackground,
            [nameof(ChatAppearanceSettings.UserBubbleBorder)] = _chatAppearance.UserBubbleBorder,
            [nameof(ChatAppearanceSettings.UserTextColor)] = _chatAppearance.UserTextColor,
            [nameof(ChatAppearanceSettings.AssistantTextColor)] = _chatAppearance.AssistantTextColor,
            [nameof(ChatAppearanceSettings.BoldTextColor)] = _chatAppearance.BoldTextColor,
            [nameof(ChatAppearanceSettings.InlineCodeBackground)] = _chatAppearance.InlineCodeBackground,
            [nameof(ChatAppearanceSettings.InlineCodeTextColor)] = _chatAppearance.InlineCodeTextColor,
            [nameof(ChatAppearanceSettings.CodeBlockBackground)] = _chatAppearance.CodeBlockBackground,
            [nameof(ChatAppearanceSettings.ComposerBackground)] = _chatAppearance.ComposerBackground,
            [nameof(ChatAppearanceSettings.AccentColor)] = _chatAppearance.AccentColor
        };

        foreach (var field in ChatColorFields)
        {
            if (map.TryGetValue(field.Key, out var hex))
            {
                field.SetHexSilently(hex);
            }
        }
    }

    private void ApplyAndPersistChatAppearance()
    {
        _chatAppearance = ChatAppearanceCatalog.Normalize(_chatAppearance, _settings.CustomChatPresets);
        SyncChatAppearanceSelectionsAndPreview();
        AppChatAppearanceManager.Apply(_chatAppearance);

        if (!_suppressChatAppearancePersist)
        {
            _settings.ChatAppearance = _chatAppearance.Clone();
            _store.SaveSettings(_settings);
        }
    }

    private void SyncChatAppearanceSelectionsAndPreview()
    {
        foreach (var p in ChatAppearancePresets)
        {
            p.IsSelected = string.Equals(p.Id, _chatAppearance.PresetId, StringComparison.OrdinalIgnoreCase);
        }

        var prevSuppress = _suppressChatAppearancePersist;
        _suppressChatAppearancePersist = true;
        try
        {
            SelectedBoldWeightOption = AvailableBoldWeights.FirstOrDefault(w => w.Weight == _chatAppearance.BoldWeight)
                                       ?? AvailableBoldWeights.FirstOrDefault(w => w.Weight == ChatBoldWeight.Bold);
        }
        finally
        {
            _suppressChatAppearancePersist = prevSuppress;
        }

        OnPropertyChanged(nameof(ActiveChatPresetLabel));
        OnPropertyChanged(nameof(IsCustomChatAppearance));
        OnPropertyChanged(nameof(PreviewChatCanvasBrush));
        OnPropertyChanged(nameof(PreviewUserBubbleBgBrush));
        OnPropertyChanged(nameof(PreviewUserBubbleBorderBrush));
        OnPropertyChanged(nameof(PreviewUserTextBrush));
        OnPropertyChanged(nameof(PreviewAssistantTextBrush));
        OnPropertyChanged(nameof(PreviewBoldTextBrush));
        OnPropertyChanged(nameof(PreviewBoldFontWeight));
        OnPropertyChanged(nameof(PreviewInlineCodeBgBrush));
        OnPropertyChanged(nameof(PreviewInlineCodeTextBrush));
        OnPropertyChanged(nameof(PreviewCodeBlockBgBrush));
        OnPropertyChanged(nameof(PreviewComposerBgBrush));
        OnPropertyChanged(nameof(PreviewAccentBrush));
    }
}
