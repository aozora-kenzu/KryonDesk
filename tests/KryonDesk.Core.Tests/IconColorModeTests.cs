using System.Text.Json;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed partial class IconColorModeTests
{
    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();

    [Fact]
    public void BuiltInModes_ContainsDefaultAndColorfulWithMetadata()
    {
        var modes = IconColorModeCatalog.BuiltInModes;

        Assert.Equal(2, modes.Count);
        Assert.Equal(IconColorMode.Default, modes[0].Mode);
        Assert.Equal(IconColorMode.Colorful, modes[1].Mode);
        Assert.All(modes, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Id));
            Assert.False(string.IsNullOrWhiteSpace(m.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(m.Subtitle));
        });
    }

    [Theory]
    [InlineData(IconColorMode.Default, IconColorMode.Default)]
    [InlineData(IconColorMode.Colorful, IconColorMode.Colorful)]
    [InlineData((IconColorMode)99, IconColorMode.Default)]
    [InlineData((IconColorMode)(-1), IconColorMode.Default)]
    public void Normalize_HandlesValidAndInvalidValues(IconColorMode input, IconColorMode expected)
    {
        Assert.Equal(expected, IconColorModeCatalog.Normalize(input));
    }

    [Theory]
    [InlineData("antigravity", true)]
    [InlineData("gemini", true)]
    [InlineData("claude", true)]
    [InlineData("github-copilot", true)]
    [InlineData("connector-github", true)]
    [InlineData("connector-google-drive", true)]
    [InlineData("CLAUDE", true)]
    [InlineData("folder", false)]
    [InlineData("trash", false)]
    [InlineData("sparkles", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsBrandIcon_IdentifiesBrandIconsAccurately(string? iconName, bool expected)
    {
        Assert.Equal(expected, IconColorModeCatalog.IsBrandIcon(iconName));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("gemini")]
    [InlineData("claude")]
    [InlineData("github-copilot")]
    [InlineData("connector-github")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryGetSemanticColorHex_ReturnsFalseForBrandOrEmptyNames(string? iconName)
    {
        Assert.False(IconColorModeCatalog.TryGetSemanticColorHex(iconName, out var hex));
        Assert.Equal(string.Empty, hex);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("folder-open")]
    [InlineData("file")]
    [InlineData("plus")]
    [InlineData("check")]
    [InlineData("trash")]
    [InlineData("stop")]
    [InlineData("alert")]
    [InlineData("git-branch")]
    [InlineData("sparkles")]
    [InlineData("bot")]
    [InlineData("terminal")]
    [InlineData("code")]
    [InlineData("key")]
    [InlineData("shield")]
    [InlineData("clock")]
    [InlineData("settings")]
    [InlineData("chart-column")]
    [InlineData("undo")]
    [InlineData("text-wrap")]
    [InlineData("save")]
    [InlineData("full-screen")]
    [InlineData("notification")]
    [InlineData("upload")]
    [InlineData("paint-board")]
    public void TryGetSemanticColorHex_ReturnsValidHexForCoreIcons(string iconName)
    {
        Assert.True(IconColorModeCatalog.TryGetSemanticColorHex(iconName, out var hex));
        Assert.Matches(HexColorRegex(), hex);
    }

    [Fact]
    public void StopIcon_HasRedSemanticColorHex()
    {
        Assert.True(IconColorModeCatalog.TryGetSemanticColorHex("stop", out var hex));
        Assert.Equal("#f87171", hex, ignoreCase: true);
    }

    [Fact]
    public void AllEmbeddedSvgIcons_AreExplicitlyMappedOrMarkedAsBrand()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        DirectoryInfo? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "KryonDesk.slnx")))
            {
                repoRoot = dir;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(repoRoot);
        var iconsDir = Path.Combine(repoRoot!.FullName, "src", "KryonDesk.App", "Assets", "Icons");
        Assert.True(Directory.Exists(iconsDir), $"Icons directory not found: {iconsDir}");

        var svgNames = Directory.EnumerateFiles(iconsDir, "*.svg")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(svgNames);

        var unmapped = new List<string>();
        foreach (var name in svgNames)
        {
            if (IconColorModeCatalog.IsBrandIcon(name))
            {
                continue;
            }

            if (!IconColorModeCatalog.TryGetSemanticColorHex(name, out var hex) || !HexColorRegex().IsMatch(hex))
            {
                unmapped.Add(name);
            }
        }

        Assert.True(unmapped.Count == 0, $"Unmapped SVG icons: {string.Join(", ", unmapped)}");
    }

    [Fact]
    public void AppSettings_IconColorMode_JsonRoundTripAndDefaultFallback()
    {
        var missingProperty = JsonSerializer.Deserialize<AppSettings>("""{"DisplayName":"AKZ"}""");
        Assert.NotNull(missingProperty);
        Assert.Equal(IconColorMode.Default, missingProperty!.IconColorMode);

        var original = new AppSettings { IconColorMode = IconColorMode.Colorful };
        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(restored);
        Assert.Equal(IconColorMode.Colorful, restored!.IconColorMode);
    }
}
