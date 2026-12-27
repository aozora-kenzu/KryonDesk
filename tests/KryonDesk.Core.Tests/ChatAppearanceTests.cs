using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed partial class ChatAppearanceTests
{
    [GeneratedRegex("^#[0-9a-f]{6}$")]
    private static partial Regex LowerHexRegex();

    [Fact]
    public void BuiltInPresets_HaveUniqueIdsAndValidHexColors()
    {
        var presets = ChatAppearanceCatalog.BuiltInPresets;
        Assert.True(presets.Count >= 4);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in presets)
        {
            Assert.True(ids.Add(preset.Id), $"Duplicate preset id: {preset.Id}");
            Assert.False(string.IsNullOrWhiteSpace(preset.DisplayName));
            var s = preset.Settings;
            Assert.Matches(LowerHexRegex(), s.CanvasBackground);
            Assert.Matches(LowerHexRegex(), s.UserBubbleBackground);
            Assert.Matches(LowerHexRegex(), s.UserBubbleBorder);
            Assert.Matches(LowerHexRegex(), s.UserTextColor);
            Assert.Matches(LowerHexRegex(), s.AssistantTextColor);
            Assert.Matches(LowerHexRegex(), s.BoldTextColor);
            Assert.Matches(LowerHexRegex(), s.InlineCodeBackground);
            Assert.Matches(LowerHexRegex(), s.InlineCodeTextColor);
            Assert.Matches(LowerHexRegex(), s.CodeBlockBackground);
            Assert.Matches(LowerHexRegex(), s.ComposerBackground);
            Assert.Matches(LowerHexRegex(), s.AccentColor);
        }
    }

    [Theory]
    [InlineData("#fff", true, "#ffffff")]
    [InlineData("ABC", true, "#aabbcc")]
    [InlineData("#123456", true, "#123456")]
    [InlineData("  #0F172A  ", true, "#0f172a")]
    [InlineData("60A5FA", true, "#60a5fa")]
    [InlineData("", false, "")]
    [InlineData("#12", false, "")]
    [InlineData("#12345", false, "")]
    [InlineData("#zzzzzz", false, "")]
    [InlineData("not-a-color", false, "")]
    public void TryNormalizeHex_ValidatesAndNormalizes(string input, bool expectedOk, string expectedHex)
    {
        var ok = ChatAppearanceCatalog.TryNormalizeHex(input, out var normalized);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedHex, normalized);
    }

    [Fact]
    public void Normalize_DetectsPresetVsCustomAndFallbacksInvalidValues()
    {
        var tokyo = ChatAppearanceCatalog.ResolvePreset("tokyo-night")!.Settings.Clone();
        var normTokyo = ChatAppearanceCatalog.Normalize(tokyo);
        Assert.Equal("tokyo-night", normTokyo.PresetId);
        Assert.False(ChatAppearanceCatalog.IsDefault(normTokyo));

        var cloudflare = ChatAppearanceCatalog.ResolvePreset("cloudflare");
        Assert.NotNull(cloudflare);
        Assert.Equal("Cloudflare Dark", cloudflare!.DisplayName);
        Assert.Equal("#f38020", cloudflare.Settings.AccentColor);
        Assert.Equal("#fb923c", cloudflare.Settings.BoldTextColor);

        var cloudflareV2 = ChatAppearanceCatalog.ResolvePreset("cloudflare-v2");
        Assert.NotNull(cloudflareV2);
        Assert.Equal("Cloudflare Dark v2", cloudflareV2!.DisplayName);
        Assert.Equal("#0b1117", cloudflareV2.Settings.CanvasBackground);
        Assert.Equal("#151c24", cloudflareV2.Settings.ComposerBackground);
        Assert.Equal("#1c2733", cloudflareV2.Settings.UserBubbleBackground);
        Assert.Equal("#3a2a1a", cloudflareV2.Settings.UserBubbleBorder);
        Assert.Equal("#f3f4f6", cloudflareV2.Settings.UserTextColor);
        Assert.Equal("#e5e7eb", cloudflareV2.Settings.AssistantTextColor);
        Assert.Equal("#fde68a", cloudflareV2.Settings.BoldTextColor);
        Assert.Equal("#60a5fa", cloudflareV2.Settings.AccentColor);
        Assert.Equal("#2a1a0e", cloudflareV2.Settings.InlineCodeBackground);
        Assert.Equal("#f6821f", cloudflareV2.Settings.InlineCodeTextColor);
        Assert.Equal("#0d1117", cloudflareV2.Settings.CodeBlockBackground);

        tokyo.BoldTextColor = "#fde047";
        tokyo.BoldWeight = ChatBoldWeight.ExtraBold;
        var normCustom = ChatAppearanceCatalog.Normalize(tokyo);
        Assert.Equal(ChatAppearanceCatalog.CustomPresetId, normCustom.PresetId);
        Assert.Equal("#fde047", normCustom.BoldTextColor);
        Assert.Equal(ChatBoldWeight.ExtraBold, normCustom.BoldWeight);

        var broken = new ChatAppearanceSettings
        {
            CanvasBackground = "invalid",
            BoldWeight = (ChatBoldWeight)999
        };
        var normBroken = ChatAppearanceCatalog.Normalize(broken);
        Assert.Equal("#000000", normBroken.CanvasBackground);
        Assert.Equal(ChatBoldWeight.Bold, normBroken.BoldWeight);
        Assert.True(ChatAppearanceCatalog.IsDefault(normBroken));
    }

    [Fact]
    public void AppSettings_ChatAppearance_JsonRoundTripAndLegacyFallback()
    {
        var legacy = JsonSerializer.Deserialize<AppSettings>("""{"DisplayName":"AKZ"}""");
        Assert.NotNull(legacy);
        Assert.NotNull(legacy!.ChatAppearance);
        Assert.True(ChatAppearanceCatalog.IsDefault(legacy.ChatAppearance));

        var original = new AppSettings
        {
            ChatAppearance = new ChatAppearanceSettings
            {
                PresetId = "custom",
                CanvasBackground = "#10141d",
                UserBubbleBackground = "#1b2436",
                UserBubbleBorder = "#2e3d59",
                UserTextColor = "#f8fafc",
                AssistantTextColor = "#e2e8f0",
                BoldTextColor = "#fde68a",
                BoldWeight = ChatBoldWeight.ExtraBold,
                InlineCodeBackground = "#1e293b",
                InlineCodeTextColor = "#7dd3fc",
                CodeBlockBackground = "#0f172a",
                ComposerBackground = "#151c2c",
                AccentColor = "#38bdf8"
            }
        };

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(restored);
        Assert.Equal("#10141d", restored!.ChatAppearance.CanvasBackground);
        Assert.Equal("#fde68a", restored.ChatAppearance.BoldTextColor);
        Assert.Equal(ChatBoldWeight.ExtraBold, restored.ChatAppearance.BoldWeight);
        Assert.Equal(ChatAppearanceCatalog.CustomPresetId, ChatAppearanceCatalog.Normalize(restored.ChatAppearance).PresetId);
    }

    [Fact]
    public void CustomPresets_UpsertUpdateNormalizeAndJsonRoundTrip()
    {
        var list = new List<CustomChatAppearancePreset>();
        var customSettings = ChatAppearanceCatalog.CreateDefault();
        customSettings.AccentColor = "#f38020";
        customSettings.BoldTextColor = "#fbbf24";

        var (created, updated1) = ChatAppearanceCatalog.UpsertCustomPreset(list, "  My Orange  ", customSettings);
        Assert.False(updated1);
        Assert.Equal("My Orange", created.Name);
        Assert.StartsWith("user-", created.Id);
        Assert.Single(list);

        var matched = ChatAppearanceCatalog.Normalize(customSettings, list);
        Assert.Equal(created.Id, matched.PresetId);

        // Update preset yang sama (case-insensitive)
        customSettings.BoldWeight = ChatBoldWeight.ExtraBold;
        var (updatedPreset, updated2) = ChatAppearanceCatalog.UpsertCustomPreset(list, "my orange", customSettings);
        Assert.True(updated2);
        Assert.Equal(created.Id, updatedPreset.Id);
        Assert.Equal(ChatBoldWeight.ExtraBold, updatedPreset.Settings.BoldWeight);
        Assert.Single(list);

        // Round-trip JSON + fallback legacy tanpa CustomChatPresets
        var legacy = JsonSerializer.Deserialize<AppSettings>("""{"DisplayName":"AKZ"}""");
        Assert.NotNull(legacy);
        Assert.Empty(legacy!.CustomChatPresets);

        var appSettings = new AppSettings
        {
            ChatAppearance = updatedPreset.Settings.Clone(),
            CustomChatPresets = list
        };
        var json = JsonSerializer.Serialize(appSettings);
        var restored = JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(restored);
        Assert.Single(restored!.CustomChatPresets);
        Assert.Equal(created.Id, restored.CustomChatPresets[0].Id);
        Assert.Equal(created.Id, ChatAppearanceCatalog.Normalize(restored.ChatAppearance, restored.CustomChatPresets).PresetId);
    }
}
