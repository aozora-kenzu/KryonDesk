using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class SecurityAndStorageTests
{
    [Fact]
    public void Dpapi_RoundTrip_EncryptsAndDecryptsSecret()
    {
        const string secret = "sk-test-secret-value-1234567890abcdef";
        var encrypted = DpapiSecretStore.Encrypt(secret);

        Assert.StartsWith(DpapiSecretStore.Prefix, encrypted);
        Assert.NotEqual(secret, encrypted);
        Assert.Equal(secret, DpapiSecretStore.Decrypt(encrypted));
    }

    [Fact]
    public void Dpapi_Encrypt_IsIdempotentForAlreadyEncryptedValue()
    {
        var encrypted = DpapiSecretStore.Encrypt("ghp_1234567890abcdefghijklmnopqrstuvwx");
        var twice = DpapiSecretStore.Encrypt(encrypted);
        Assert.Equal(encrypted, twice);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("short", "*****")]
    [InlineData("sk-1234567890abcdef", "sk-1...cdef")]
    public void Dpapi_Mask_MasksAppropriately(string input, string expected)
    {
        Assert.Equal(expected, DpapiSecretStore.Mask(input));
    }

    [Theory]
    [InlineData("Key is sk-1234567890abcdefghijklmnop")]
    [InlineData("Anthropic sk-ant-api03-1234567890abcdefgh")]
    [InlineData("OpenRouter sk-or-v1-1234567890abcdef123456")]
    [InlineData("PAT ghp_1234567890abcdefghijklmnop")]
    [InlineData("Fine github_pat_1234567890_abcdefghijklmnop")]
    [InlineData("Gemini AIzaSyA1234567890abcdefghijklmnopqr")]
    [InlineData("Authorization: Bearer supersecretvalue12345")]
    public void SecretRedactor_RedactsKnownKeyFormats(string raw)
    {
        var redactor = new SecretRedactor();
        var redacted = redactor.Redact(raw);
        Assert.Contains(SecretRedactor.Replacement, redacted);
    }

    [Fact]
    public void SecretRedactor_RedactsRegisteredCustomSecret()
    {
        var redactor = new SecretRedactor();
        redactor.RegisterSecret("custom-internal-token-998877");
        var output = redactor.Redact("Header token=custom-internal-token-998877 ok");
        Assert.Equal("Header token=[REDACTED] ok", output);
    }

    [Fact]
    public void PortablePaths_UsesSubfolderDataNextToBaseDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_paths_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            paths.EnsureDirectories();

            Assert.Equal(Path.Combine(temp, "data"), paths.DataDirectory);
            Assert.True(Directory.Exists(paths.ConversationsDirectory));
            Assert.True(Directory.Exists(paths.LogsDirectory));
            Assert.True(Directory.Exists(paths.UpdatesDirectory));
            Assert.EndsWith("safeid.json", paths.GetConversationFile("safe:id?"));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void JsonFileStore_SaveAtomicAndLoad_RoundTrips()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_json_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var data = new KryonDesk.Core.Models.AppSettings { DisplayName = "Tester", MaxAgentSteps = 9 };
            JsonFileStore.SaveAtomic(temp, data);
            var loaded = JsonFileStore.LoadOrDefault(temp, () => new KryonDesk.Core.Models.AppSettings());
            Assert.Equal("Tester", loaded.DisplayName);
            Assert.Equal(9, loaded.MaxAgentSteps);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void WorkspaceStore_SeedsAllSixDefaultProviders()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_ws_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new WorkspaceStore(new PortablePaths(temp), new SecretRedactor());
            var providers = store.LoadProviders();
            Assert.True(providers.Count >= 6);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.OpenAI);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.OpenRouter);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.Anthropic);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.Gemini);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.GitHubModels);
            Assert.Contains(providers, p => p.Kind == KryonDesk.Core.Models.ProviderKind.CustomOpenAi);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData("1.0.1", "1.0.0", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("0.9.9", "1.0.0", -1)]
    [InlineData("v2.1.0", "1.9.9", 1)]
    public void GitHubUpdateService_CompareSemVer_ReturnsExpected(string a, string b, int expected)
    {
        Assert.Equal(expected, GitHubUpdateService.CompareSemVer(a, b));
    }

    [Fact]
    public void GitHubUpdateService_ParseSha256_ExtractsHashToken()
    {
        const string validHash = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
        var hash = GitHubUpdateService.ParseSha256($"{validHash}  KryonDesk.exe\r\n");
        Assert.Equal(validHash.ToLowerInvariant(), hash);

        // Hash yang tidak tepat 64 karakter hex harus ditolak (BUG-T42)
        Assert.Equal(string.Empty, GitHubUpdateService.ParseSha256("ABCDEF0123456789  KryonDesk.exe\r\n"));
    }

    [Fact]
    public void WindowStateService_ClampsOutOfScreenCoordinates()
    {
        var state = new KryonDesk.Core.Models.WindowState { X = 9000, Y = -500, Width = 1200, Height = 800 };
        var clamped = WindowStateService.ClampToVirtualBounds(state, 0, 0, 1920, 1080);
        Assert.Equal(720, clamped.X);
        Assert.Equal(0, clamped.Y);
    }

    [Fact]
    public void GitHubUpdateService_CurrentVersion_MatchesAssemblyVersionAndStripsMetadata()
    {
        Assert.Equal("2.1.2", GitHubUpdateService.CurrentVersion);
        Assert.Equal("1.0.5", GitHubUpdateService.ExtractCleanVersion("v1.0.5+abc1234"));
    }

    [Fact]
    public void AppSettings_DefaultsPreferredIdeCommandToZed()
    {
        var settings = new KryonDesk.Core.Models.AppSettings();
        Assert.Equal("zed", settings.PreferredIdeCommand);
        Assert.Equal("Ioskeley Mono", settings.FontFamily);
    }

    [Fact]
    public void AppFontCatalog_ContainsAllBundledFonts_NormalizesAndPersists()
    {
        var names = KryonDesk.Core.Models.AppFontCatalog.BuiltInFonts.Select(f => f.FamilyName).ToList();
        Assert.Equal(5, names.Count);
        Assert.Contains("Ioskeley Mono", names);
        Assert.Contains("Cascadia Code", names);
        Assert.Contains("Fira Code", names);
        Assert.Contains("JetBrains Mono", names);
        Assert.Contains("Monaspace Neon Frozen", names);

        Assert.Equal("Ioskeley Mono", KryonDesk.Core.Models.AppFontCatalog.NormalizeFamilyName(null));
        Assert.Equal("Ioskeley Mono", KryonDesk.Core.Models.AppFontCatalog.NormalizeFamilyName("UnknownFont"));
        Assert.Equal("JetBrains Mono", KryonDesk.Core.Models.AppFontCatalog.NormalizeFamilyName("jetbrains mono"));
        Assert.Equal("Monaspace Neon Frozen", KryonDesk.Core.Models.AppFontCatalog.NormalizeFamilyName("  Monaspace Neon  "));
        Assert.Equal("Monaspace Neon Frozen", KryonDesk.Core.Models.AppFontCatalog.NormalizeFamilyName("monaspace neon frozen"));

        var temp = Path.Combine(Path.GetTempPath(), "kryon_font_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var store = new WorkspaceStore(paths, new SecretRedactor());
            var settings = store.LoadSettings();
            settings.FontFamily = "Cascadia Code";
            store.SaveSettings(settings);

            var reloaded = store.LoadSettings();
            Assert.Equal("Cascadia Code", reloaded.FontFamily);
            Assert.Equal(KryonDesk.Core.Models.AppFontCatalog.DefaultChatFontSize, reloaded.ChatFontSize);

            settings.ChatFontSize = 16.5;
            store.SaveSettings(settings);
            Assert.Equal(16.5, store.LoadSettings().ChatFontSize);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 13.0)]
    [InlineData(-5, 13.0)]
    [InlineData(double.NaN, 13.0)]
    [InlineData(double.PositiveInfinity, 13.0)]
    [InlineData(8.0, 10.0)]
    [InlineData(10.0, 10.0)]
    [InlineData(14.0, 14.0)]
    [InlineData(16.3, 16.5)]
    [InlineData(30.0, 22.0)]
    public void AppFontCatalog_NormalizeChatFontSize_ClampsAndFallsBack(double input, double expected)
    {
        Assert.Equal(expected, KryonDesk.Core.Models.AppFontCatalog.NormalizeChatFontSize(input));
    }
}
