using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class EncryptedBackupTests
{
    [Fact]
    public void CreateAndRestoreBackup_RoundTripsDataAndReEncryptsDpapiSecrets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-backup-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var dstDir = Path.Combine(tempRoot, "dst");
        var backupFile = Path.Combine(tempRoot, "portable.kryonbackup");

        try
        {
            var srcPaths = new PortablePaths(srcDir);
            srcPaths.EnsureDirectories();
            var srcRedactor = new SecretRedactor();
            var srcStore = new WorkspaceStore(srcPaths, srcRedactor);

            const string apiKey = "sk-test-portable-backup-secret-123456";
            const string webhookUrl = "https://discord.com/api/webhooks/1/secret-backup";
            const string botToken = "888999:BackupTelegramSecret";

            srcStore.SaveSettings(new AppSettings { DisplayName = "PortableUser", MonthlyByokBudgetUsd = 42.5 });
            srcStore.SaveProviders([new ProviderConfig { Id = "openai", Name = "OpenAI", Kind = ProviderKind.OpenAI, EncryptedApiKey = DpapiSecretStore.Encrypt(apiKey) }]);
            srcStore.SaveAutomations([new AutomationTask { Name = "Daily", NotificationKind = AutomationNotificationKind.Telegram, WebhookUrl = webhookUrl, TelegramBotToken = botToken, TelegramChatId = "-10099" }]);
            srcStore.SaveConversation(new ConversationRecord { Id = "conv-99", Title = "Migrated Chat", Messages = [new ChatMessage { Role = "user", Content = "Hello new PC" }] });
            File.WriteAllText(Path.Combine(srcPaths.MemoryDirectory, "project.md"), "Remember portable backup.");
            File.WriteAllText(Path.Combine(srcPaths.SkillsDirectory, "audit.md"), "Run audit steps.");

            const string passphrase = "Correct-Horse-Battery-Staple!";
            var exported = EncryptedBackupService.CreateBackup(srcPaths, backupFile, passphrase);

            Assert.True(exported.FileCount >= 5);
            Assert.True(exported.PortableSecretsCount >= 3);
            Assert.True(File.Exists(backupFile));

            // Header magic & version valid, dan tidak ada secret plaintext di dalam file arsip terenkripsi
            var rawArchive = File.ReadAllBytes(backupFile);
            Assert.Equal((byte)'K', rawArchive[0]);
            Assert.Equal((byte)'D', rawArchive[1]);
            Assert.Equal((byte)'B', rawArchive[2]);
            Assert.Equal((byte)'K', rawArchive[3]);
            Assert.Equal(EncryptedBackupService.FormatVersion, rawArchive[4]);
            var rawText = Encoding.Latin1.GetString(rawArchive);
            Assert.DoesNotContain(apiKey, rawText);
            Assert.DoesNotContain(webhookUrl, rawText);
            Assert.DoesNotContain(botToken, rawText);
            Assert.DoesNotContain("Hello new PC", rawText);

            // Restore ke direktori baru
            var dstPaths = new PortablePaths(dstDir);
            var restored = EncryptedBackupService.RestoreBackup(dstPaths, backupFile, passphrase);
            Assert.Equal(exported.FileCount, restored.RestoredFileCount);
            Assert.Equal(exported.PortableSecretsCount, restored.ReEncryptedSecretsCount);

            // File JSON rahasia di disk tujuan kembali memakai prefix dpapi:
            var rawProviders = File.ReadAllText(dstPaths.ProvidersFile);
            Assert.Contains("dpapi:", rawProviders);
            Assert.DoesNotContain(apiKey, rawProviders);
            Assert.DoesNotContain("__kryon_portable_secret__:", rawProviders);

            var dstStore = new WorkspaceStore(dstPaths, new SecretRedactor());
            Assert.Equal("PortableUser", dstStore.LoadSettings().DisplayName);
            Assert.Equal(42.5, dstStore.LoadSettings().MonthlyByokBudgetUsd);
            var restoredOpenAi = Assert.Single(dstStore.LoadProviders(), p => p.Id == "openai");
            Assert.Equal(apiKey, DpapiSecretStore.Decrypt(restoredOpenAi.EncryptedApiKey));
            Assert.Equal(webhookUrl, dstStore.LoadAutomations()[0].WebhookUrl);
            Assert.Equal(botToken, dstStore.LoadAutomations()[0].TelegramBotToken);
            Assert.Single(dstStore.LoadConversations());
            Assert.Equal("Remember portable backup.", File.ReadAllText(Path.Combine(dstPaths.MemoryDirectory, "project.md")));
            Assert.Equal("Run audit steps.", File.ReadAllText(Path.Combine(dstPaths.SkillsDirectory, "audit.md")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void RestoreBackup_RejectsWrongPassphraseAndTamperedCiphertext()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-backup-err-{Guid.NewGuid():N}");
        var srcPaths = new PortablePaths(Path.Combine(tempRoot, "src"));
        var dstPaths = new PortablePaths(Path.Combine(tempRoot, "dst"));
        var backupFile = Path.Combine(tempRoot, "test.kryonbackup");

        try
        {
            srcPaths.EnsureDirectories();
            new WorkspaceStore(srcPaths, new SecretRedactor()).SaveSettings(new AppSettings { DisplayName = "Safe" });
            EncryptedBackupService.CreateBackup(srcPaths, backupFile, "ValidPassphrase#1");

            Assert.Throws<CryptographicException>(() =>
                EncryptedBackupService.RestoreBackup(dstPaths, backupFile, "WrongPassphrase#2"));
            Assert.False(File.Exists(dstPaths.SettingsFile));

            // Flip 1 byte di bagian ciphertext
            var tampered = File.ReadAllBytes(backupFile);
            tampered[^1] ^= 0xFF;
            File.WriteAllBytes(backupFile, tampered);

            Assert.Throws<CryptographicException>(() =>
                EncryptedBackupService.RestoreBackup(dstPaths, backupFile, "ValidPassphrase#1"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void RestoreBackup_RejectsZipSlipEntry()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kryon-backup-slip-{Guid.NewGuid():N}");
        var dstPaths = new PortablePaths(Path.Combine(tempRoot, "dst"));
        var backupFile = Path.Combine(tempRoot, "evil.kryonbackup");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var evil = zip.CreateEntry("../evil.txt");
                using var s = evil.Open();
                s.Write("pwned"u8);
            }

            const string pass = "ValidPassphrase#1";
            File.WriteAllBytes(backupFile, EncryptedBackupService.EncryptArchiveBytesForTest(ms.ToArray(), pass));

            Assert.Throws<InvalidDataException>(() =>
                EncryptedBackupService.RestoreBackup(dstPaths, backupFile, pass));
            Assert.False(File.Exists(Path.Combine(tempRoot, "dst", "evil.txt")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
