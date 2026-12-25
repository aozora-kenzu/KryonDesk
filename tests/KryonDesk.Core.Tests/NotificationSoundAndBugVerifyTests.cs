using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class NotificationSoundAndBugVerifyTests
{
    private static byte[] BuildSyntheticPcm16Wav(short sampleValue, int sampleCount, bool includeListChunk = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        var dataBytes = sampleCount * 2;
        var extraBytes = includeListChunk ? 12 : 0; // "LIST" + len(4) + "INFO"
        bw.Write("RIFF"u8);
        bw.Write(36 + extraBytes + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);     // PCM
        bw.Write((short)1);     // Mono
        bw.Write(44100);
        bw.Write(88200);
        bw.Write((short)2);
        bw.Write((short)16);

        if (includeListChunk)
        {
            bw.Write("LIST"u8);
            bw.Write(4);
            bw.Write("INFO"u8);
        }

        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (var i = 0; i < sampleCount; i++)
        {
            bw.Write(sampleValue);
        }
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void NotificationSoundCatalog_ContainsRecommendedPresetsAndResolvesFallback()
    {
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "default");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "soft-glass");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "crystal-ping");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "warm-marimba");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "subtle-pop");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.Id == "digital-pulse");
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.IsSystemDefault);
        Assert.Contains(NotificationSoundCatalog.BuiltInSounds, s => s.IsCustom);

        Assert.Equal("default", NotificationSoundCatalog.Resolve("unknown-id").Id);
        Assert.Equal("soft-glass", NotificationSoundCatalog.Resolve("SOFT-GLASS").Id);
    }

    [Fact]
    public void WavAudioProcessor_ScalesPcm16VolumeAndHandlesExtraChunks()
    {
        var wav = BuildSyntheticPcm16Wav(20_000, 100, includeListChunk: true);
        Assert.True(WavAudioProcessor.IsValidWavHeader(wav));
        Assert.False(WavAudioProcessor.IsValidWavHeader([1, 2, 3]));

        Assert.Null(WavAudioProcessor.ApplyVolumeToPcmWav(wav, 0));
        Assert.Null(WavAudioProcessor.ApplyVolumeToPcmWav([0, 1, 2], 80));

        var full = WavAudioProcessor.ApplyVolumeToPcmWav(wav, 100)!;
        var half = WavAudioProcessor.ApplyVolumeToPcmWav(wav, 50)!;

        // Sampel terakhir selalu berada di akhir chunk "data"
        var fullSample = BitConverter.ToInt16(full, full.Length - 2);
        var halfSample = BitConverter.ToInt16(half, half.Length - 2);
        Assert.Equal(20_000, fullSample);
        Assert.True(halfSample > 0 && halfSample < 10_000);
    }

    [Fact]
    public void PortablePaths_IncludesSoundsDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-sounds-{Guid.NewGuid():N}");
        var paths = new PortablePaths(dir);
        Assert.Equal(Path.Combine(paths.DataDirectory, "sounds"), paths.SoundsDirectory);
    }

    [Fact]
    public void AllEmbeddedWavFiles_AreRegisteredInNotificationSoundCatalogAndValidWav()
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
        var soundsDir = Path.Combine(repoRoot!.FullName, "src", "KryonDesk.App", "Assets", "Sounds");
        Assert.True(Directory.Exists(soundsDir), $"Sounds directory not found: {soundsDir}");

        var registeredFiles = NotificationSoundCatalog.BuiltInSounds
            .Where(s => !string.IsNullOrWhiteSpace(s.AssetFileName))
            .Select(s => s.AssetFileName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var wavFiles = Directory.EnumerateFiles(soundsDir, "*.wav")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.NotEmpty(wavFiles);

        var unregistered = new List<string>();
        var invalidHeaders = new List<string>();
        foreach (var wavPath in wavFiles)
        {
            var fileName = Path.GetFileName(wavPath);
            if (!registeredFiles.Contains(fileName))
            {
                unregistered.Add(fileName);
            }

            var bytes = File.ReadAllBytes(wavPath);
            if (!WavAudioProcessor.IsValidWavHeader(bytes))
            {
                invalidHeaders.Add(fileName);
            }
        }

        Assert.True(unregistered.Count == 0, $"Unregistered WAV assets: {string.Join(", ", unregistered)}");
        Assert.True(invalidHeaders.Count == 0, $"Invalid WAV headers: {string.Join(", ", invalidHeaders)}");
    }

    [Fact]
    public async Task GitHubUpdateService_UpdaterScript_VerifiesStartupAndRollsBackOnEarlyExit()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"kryon-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new PortablePaths(dir);
            paths.EnsureDirectories();
            var dummyExe = Path.Combine(paths.UpdatesDirectory, "staged-update.exe.new");
            await File.WriteAllBytesAsync(dummyExe, [1, 2, 3, 4]);
            var expectedSha = await GitHubUpdateService.ComputeSha256Async(dummyExe);

            var info = new UpdateInfo
            {
                IsUpdateAvailable = true,
                LatestVersion = "9.9.9",
                ExeDownloadUrl = "https://github.com/aozora-kenzu/KryonDesk/releases/download/v9.9.9/KryonDesk.exe",
                Sha256DownloadUrl = "https://github.com/aozora-kenzu/KryonDesk/releases/download/v9.9.9/KryonDesk.exe.sha256",
                ExpectedSha256 = expectedSha
            };

            // Gunakan fake HttpClient yang mengembalikan isi staged exe dan file .sha256
            using var handler = new FakeBytesHandler([1, 2, 3, 4], $"{expectedSha}  KryonDesk.exe\r\n");
            using var http = new HttpClient(handler);
            var service = new GitHubUpdateService(http, paths, new AppLogService(paths, new KryonDesk.Core.Security.SecretRedactor()));
            var (ok, msg, scriptPath) = await service.DownloadAndPrepareUpdateAsync(info);
            Assert.True(ok, msg);
            Assert.NotNull(scriptPath);

            var script = await File.ReadAllTextAsync(scriptPath!);
            Assert.Contains("-PassThru", script);
            Assert.Contains("HasExited", script);
            Assert.Contains("startupHealthy", script);
            Assert.Contains("Move-Item -LiteralPath $backupExe -Destination $currentExe -Force", script);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed class FakeBytesHandler(byte[] exePayload, string shaText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSha = request.RequestUri?.AbsolutePath.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) == true;
            HttpContent content = isSha
                ? new StringContent(shaText)
                : new ByteArrayContent(exePayload);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }
}
