using System.Diagnostics;
using System.Text.Json;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class AgyAndMultiAccountTests
{
    [Fact]
    public void WorkspaceStore_MigratesLegacyCopilotPatToMultiAccountAndAutoInjectsAntigravityCli()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_multiacc_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var redactor = new SecretRedactor();

            // Simulasikan providers.json lama tanpa AntigravityCli tetapi memiliki PAT Copilot legacy
            var legacyPat = "github_pat_legacy_secret_token_99999";
            var legacyProviders = new List<ProviderConfig>
            {
                new()
                {
                    Id = "openai",
                    Name = "OpenAI",
                    Kind = ProviderKind.OpenAI,
                    BaseUrl = "https://api.openai.com/v1",
                    EncryptedApiKey = DpapiSecretStore.Encrypt("sk-openai-secret-11111")
                },
                new()
                {
                    Id = "github-models",
                    Name = "GitHub Copilot",
                    Kind = ProviderKind.GitHubModels,
                    BaseUrl = "Portable Copilot CLI (ACP)",
                    EncryptedApiKey = DpapiSecretStore.Encrypt(legacyPat)
                }
            };
            paths.EnsureDirectories();
            JsonFileStore.SaveAtomic(paths.ProvidersFile, legacyProviders);

            using var store = new WorkspaceStore(paths, redactor);
            var loadedProviders = store.LoadProviders();

            // Antigravity CLI otomatis disisipkan pada daftar provider
            var agyProvider = loadedProviders.FirstOrDefault(p => p.Kind == ProviderKind.AntigravityCli);
            Assert.NotNull(agyProvider);
            Assert.True(agyProvider.IsAccountBased);
            Assert.True(loadedProviders.First(p => p.Kind == ProviderKind.GitHubModels).IsAccountBased);
            Assert.False(loadedProviders.First(p => p.Kind == ProviderKind.OpenAI).IsAccountBased);

            // PAT lama otomatis dimigrasikan menjadi akun Copilot pertama
            var accounts = store.LoadAccounts(loadedProviders);
            Assert.Single(accounts.CopilotAccounts);
            Assert.Equal(accounts.CopilotAccounts[0].Id, accounts.ActiveCopilotAccountId);
            Assert.Equal(legacyPat, DpapiSecretStore.Decrypt(accounts.CopilotAccounts[0].EncryptedPat));
            Assert.True(File.Exists(paths.AccountsFile));

            // Multi-PAT baru ikut terdaftar di SecretRedactor
            var secondPat = "github_pat_second_account_secret_88888";
            accounts.CopilotAccounts.Add(new CopilotAccountProfile
            {
                Id = "work",
                Label = "Work GitHub",
                EncryptedPat = DpapiSecretStore.Encrypt(secondPat)
            });
            store.SaveAccounts(accounts);

            var redacted = redactor.Redact($"Tokens: {legacyPat} and {secondPat} and sk-openai-secret-11111");
            Assert.DoesNotContain(legacyPat, redacted);
            Assert.DoesNotContain(secondPat, redacted);
            Assert.DoesNotContain("sk-openai-secret-11111", redacted);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ProviderRouter_ResolvesOnlyActiveCopilotAccountPat_NeverAutoRotates()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_norotate_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var redactor = new SecretRedactor();
            using var store = new WorkspaceStore(paths, redactor);
            var log = new AppLogService(paths, redactor);
            using var http = new HttpClient();
            var router = new ProviderRouter(http, store, log);

            var patB = "github_pat_account_b_token_77777";
            var accounts = new CliAccountsStoreData
            {
                ActiveCopilotAccountId = "acc-a",
                CopilotAccounts =
                [
                    new CopilotAccountProfile { Id = "acc-a", Label = "Account A (Empty)", EncryptedPat = string.Empty },
                    new CopilotAccountProfile { Id = "acc-b", Label = "Account B", EncryptedPat = DpapiSecretStore.Encrypt(patB) }
                ]
            };
            store.SaveAccounts(accounts);

            var copilotProvider = new ProviderConfig
            {
                Id = "github-models",
                Name = "GitHub Copilot",
                Kind = ProviderKind.GitHubModels,
                EncryptedApiKey = DpapiSecretStore.Encrypt("github_pat_legacy_should_not_be_used")
            };

            // Ketika akun aktif (acc-a) kosong, router TIDAK boleh auto-rotasi ke acc-b atau fallback ke legacy PAT
            Assert.Equal(string.Empty, router.ResolveApiKey(copilotProvider));

            // Override eksplisit tetap bisa mengakses acc-b
            Assert.Equal(patB, router.ResolveApiKey(copilotProvider, "acc-b"));

            // Setelah user berpindah manual ke acc-b di pengaturan, ResolveApiKey memakai acc-b
            accounts.ActiveCopilotAccountId = "acc-b";
            store.SaveAccounts(accounts);
            Assert.Equal(patB, router.ResolveApiKey(copilotProvider));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task AgentOrchestrator_AntigravityCli_WithoutConfiguredAccount_ReturnsErrorWithoutAutoCreating()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_noagyacc_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var redactor = new SecretRedactor();
            using var store = new WorkspaceStore(paths, redactor);
            var log = new AppLogService(paths, redactor);
            using var http = new HttpClient();
            var agyBin = new AgyCliBinaryService(paths, log, http);
            var agyUsage = new AgyUsageService(agyBin, log);
            var agyAcp = new AgyAcpClient(paths, agyBin, redactor, log);
            var router = new ProviderRouter(http, store, log, agyBinary: agyBin, agyUsage: agyUsage, agyAcp: agyAcp);
            using var sshPool = new SshSessionPool();
            using var tools = new WorkspaceTools(redactor, sshPool);
            var mcp = new McpClientService(http, log);
            var orchestrator = new AgentOrchestrator(router, tools, mcp, log, agyAcp: agyAcp);

            var provider = WorkspaceStore.CreateDefaultAntigravityProvider();
            var ctx = new AgentRunContext
            {
                Provider = provider,
                ModelId = "auto",
                History = [new ChatMessage { Role = "user", Content = "Hello" }]
            };

            var reply = await orchestrator.RunTurnAsync(ctx);
            Assert.True(reply.IsError);
            Assert.Contains("Settings -> Accounts", reply.Content);
            Assert.Empty(store.LoadAccounts().AgyAccounts);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void PortablePaths_And_AgyCliBinaryService_IsolateMultipleAgyAccountsPerDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_agyiso_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            paths.EnsureDirectories();

            var homeWork = AgyCliBinaryService.EnsureAccountHomePrepared(paths, "work");
            var homePersonal = AgyCliBinaryService.EnsureAccountHomePrepared(paths, "personal");

            Assert.Equal(Path.Combine(paths.DataDirectory, "accounts", "agy", "work"), homeWork);
            Assert.Equal(Path.Combine(paths.DataDirectory, "accounts", "agy", "personal"), homePersonal);
            Assert.NotEqual(homeWork, homePersonal);

            var workToken = Path.Combine(paths.GetAgyAccountGeminiDirectory("work"), "antigravity-cli", "antigravity-oauth-token");
            var personalToken = Path.Combine(paths.GetAgyAccountGeminiDirectory("personal"), "antigravity-cli", "antigravity-oauth-token");
            var workUnifiedMarker = Path.Combine(paths.GetAgyAccountGeminiDirectory("work"), "antigravity-unified-session");

            File.WriteAllText(workToken, "token-work");
            File.WriteAllText(personalToken, "token-personal");
            File.WriteAllText(workUnifiedMarker, string.Empty);

            // Menyiapkan profil work hanya membersihkan marker unified-session di profil work dan membiarkan token kedua akun utuh
            AgyCliBinaryService.EnsureAccountHomePrepared(paths, "work");
            Assert.False(File.Exists(workUnifiedMarker));
            Assert.True(File.Exists(workToken));
            Assert.True(File.Exists(personalToken));

            // Logout/cleanup profil work tidak menyentuh profil personal
            AgyCliBinaryService.CleanupPortableSessionTokens(paths.GetAgyAccountGeminiDirectory("work"));
            Assert.False(File.Exists(workToken));
            Assert.True(File.Exists(personalToken));

            // Verifikasi flag lingkungan isolasi per akun
            var psi = new ProcessStartInfo("agy.exe") { UseShellExecute = false };
            psi.Environment["GEMINI_API_KEY"] = "AIzaSy-should-be-cleared";
            AgyCliBinaryService.ApplyPortableAuthEnvironment(psi, homePersonal);
            Assert.Equal("1", psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
            Assert.Equal("0", psi.Environment["AGY_UNIFIED_LOGIN"]);
            Assert.Equal("1", psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.Equal(Path.GetFullPath(homePersonal), psi.Environment["USERPROFILE"]);
            Assert.Equal(Path.GetFullPath(homePersonal), psi.Environment["HOME"]);
            Assert.False(psi.Environment.ContainsKey("GEMINI_API_KEY"));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgyCliBinaryService_And_AgyAcpClient_ParseTsvDisplayNamesAndHealCache()
    {
        var tsvOut = """
            gemini-4-neon-high	Gemini Neon (High)
            gemini-4-neon-xhigh	Gemini Neon (XHigh)
            gemini-4-neon-low	Gemini Neon (Low)
            gemini-pro-orchestrator-neon	Orchestrator (Neon)
            gemini-pro-orchestrator	Orchestrator (Carbon)
            claude-opus-5-5-low	Claude Opus 5.5 (Low)
            claude-opus-5-5-high	Claude Opus 5.5 (High)
            """;

        var entries = AgyCliBinaryService.ParseModelEntriesCliOutput(tsvOut);
        Assert.Equal(7, entries.Count);
        Assert.Equal(("gemini-4-neon-high", "Gemini Neon (High)"), entries[0]);
        Assert.Equal(("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"), entries[3]);

        var collapsed = AgyAcpClient.CollapseFlatModelVariants(entries);
        Assert.Equal(4, collapsed.BaseModels.Count);
        Assert.Equal(("gemini-4-neon", "Gemini Neon"), collapsed.BaseModels[0]);
        Assert.Equal(("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"), collapsed.BaseModels[1]);
        Assert.Equal(("gemini-pro-orchestrator", "Orchestrator (Carbon)"), collapsed.BaseModels[2]);
        Assert.Equal(("claude-opus-5-5", "Claude Opus 5.5"), collapsed.BaseModels[3]);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.High, ThinkingEffort.ExtraHigh], collapsed.EffortsByBaseId["gemini-4-neon"]);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.High], collapsed.EffortsByBaseId["claude-opus-5-5"]);
        Assert.False(collapsed.EffortsByBaseId.ContainsKey("gemini-pro-orchestrator-neon"));

        Assert.Equal("Gemini 4 Neon", AgyAcpClient.NormalizeModelDisplayName("gemini-4-neon", "gemini 4 neon high"));
        Assert.Equal("Claude Opus 5.5", AgyAcpClient.NormalizeModelDisplayName("claude-opus-5-5", "claude opus 5 5 low"));
        Assert.Equal("Orchestrator (Neon)", AgyAcpClient.NormalizeModelDisplayName("gemini-pro-orchestrator-neon", "gemini pro orchestrator neon"));
        Assert.Equal("Gemini Neon", AgyAcpClient.NormalizeModelDisplayName("gemini-4-neon", "Gemini Neon"));
    }

    [Fact]
    public void AgyAcpClient_UsageAndModelEffortDetector_WorkTogetherCleanly()
    {
        var sessionNewJson = """
            {
              "sessionId": "sess-999",
              "models": {
                "availableModels": [
                  { "modelId": "gemini-4-neon-low", "name": "Gemini Neon (Low)" },
                  { "modelId": "gemini-4-neon-high", "name": "Gemini Neon (High)" },
                  { "modelId": "gemini-pro-orchestrator-neon", "name": "Orchestrator (Neon)" }
                ]
              },
              "configOptions": [
                {
                  "id": "model",
                  "category": "model",
                  "options": [
                    { "value": "gemini-4-neon", "name": "Gemini Neon" },
                    { "value": "gemini-pro-orchestrator-neon", "name": "Orchestrator (Neon)" }
                  ]
                }
              ],
              "_meta": {
                "antigravity": {
                  "tier": { "name": "Google AI Pro" }
                }
              }
            }
            """;

        using var doc = JsonDocument.Parse(sessionNewJson);
        var models = AgyAcpClient.ParseNewSessionModels(doc.RootElement);
        Assert.Equal(2, models.Count);
        Assert.Equal("Google AI Pro", AgyAcpClient.ParseTierName(doc.RootElement));

        // Orchestrator terkunci pada Standard, sedangkan model reasoning agy mendukung hingga Max
        var orch = new ModelDescriptor { Id = "gemini-pro-orchestrator-neon", DisplayName = "Orchestrator (Neon)", ProviderKind = ProviderKind.AntigravityCli };
        ModelEffortDetector.Apply(orch);
        Assert.False(orch.SupportsReasoning);
        Assert.Equal([ThinkingEffort.Standard], orch.SupportedEfforts);

        var neon = new ModelDescriptor { Id = "gemini-4-neon", DisplayName = "Gemini Neon", ProviderKind = ProviderKind.AntigravityCli };
        ModelEffortDetector.Apply(neon);
        Assert.True(neon.SupportsReasoning);
        Assert.Contains(ThinkingEffort.Max, neon.SupportedEfforts);
        Assert.Equal("Max", ModelEffortDetector.GetDisplayLabel(ThinkingEffort.Max));

        // Pesan kuota 429 menegaskan tidak ada auto-rotasi akun
        Assert.True(AgyAcpClient.TryFormatQuotaError("Error 429 RESOURCE_EXHAUSTED", "gemini-4-neon", out var quotaMsg));
        Assert.Contains("does not automatically rotate accounts", quotaMsg);
        Assert.Contains("Settings -> Accounts", quotaMsg);

        // Parsing JSON usage agy v1.6+
        var usageJson = """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 0.42 }
                      ]
                    }
                  ]
                }
              }
            }
            """;
        var usage = AgyUsageService.ParseUsageJson(usageJson);
        Assert.NotNull(usage);
        Assert.True(usage.HasQuota);
        Assert.Single(usage.Groups);
        Assert.Equal("42% left", usage.Groups[0].Buckets[0].RemainingText);
    }

    [Fact]
    public void ConversationRewindHelper_RewindsMultiTurnHistoryRestoresEarliestFilesDeletesNewAndBlocksTraversal()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_rewind_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var appFile = Path.Combine(temp, "app.cs");
            var newFile = Path.Combine(temp, "created.cs");
            var binFile = Path.Combine(temp, "logo.png");
            File.WriteAllText(appFile, "v2");
            File.WriteAllText(newFile, "generated");
            File.WriteAllBytes(binFile, [0x89, 0x50, 0x4E, 0x47]);

            var user1 = new ChatMessage { Id = "u1", Role = "user", Content = "First prompt" };
            var asst1 = new ChatMessage
            {
                Id = "a1",
                Role = "assistant",
                Content = "Updated app.cs to v1",
                FileDiffs =
                [
                    new FileDiffRecord { RelativePath = "app.cs", BeforeContent = "v0", AfterContent = "v1", UnifiedDiff = "@@ -1 +1 @@\n-v0\n+v1", IsNewFile = false },
                    new FileDiffRecord { RelativePath = "created.cs", BeforeContent = "", AfterContent = "generated", UnifiedDiff = "@@ -0,0 +1 @@\n+generated", IsNewFile = true }
                ]
            };
            var user2 = new ChatMessage { Id = "u2", Role = "user", Content = "Second prompt" };
            var asst2 = new ChatMessage
            {
                Id = "a2",
                Role = "assistant",
                Content = "Updated app.cs to v2",
                FileDiffs =
                [
                    new FileDiffRecord { RelativePath = "app.cs", BeforeContent = "v1", AfterContent = "v2", UnifiedDiff = "@@ -1 +1 @@\n-v1\n+v2", IsNewFile = false },
                    new FileDiffRecord { RelativePath = "logo.png", UnifiedDiff = "--- binary file changed ---", IsNewFile = false },
                    new FileDiffRecord { RelativePath = "../outside.txt", BeforeContent = "nope", AfterContent = "evil", UnifiedDiff = "@@ -1 +1 @@\n-nope\n+evil", IsNewFile = false }
                ]
            };

            var conv = new ConversationRecord { Messages = [user1, asst1, user2, asst2] };
            var checkpoints = ConversationRewindHelper.BuildCheckpoints(conv);
            Assert.Equal(2, checkpoints.Count);
            Assert.Equal(2, checkpoints[0].TurnNumber);
            Assert.Equal(1, checkpoints[1].TurnNumber);
            Assert.Equal(4, checkpoints[1].MessagesToRemove);
            Assert.Equal(3, checkpoints[1].RevertibleFileCount);
            Assert.Equal(1, checkpoints[1].BinaryFileCount);

            Assert.Equal(2, ConversationRewindHelper.FindPrecedingUserMessageIndex(conv, "a2"));
            Assert.Equal(0, ConversationRewindHelper.FindPrecedingUserMessageIndex(conv, "a1"));

            var res = ConversationRewindHelper.Rewind(conv, checkpoints[1].MessageIndex, revertWorkspaceFiles: true, workspaceRoot: temp);
            Assert.True(res.Success);
            Assert.Equal("First prompt", res.RestoredPrompt);
            Assert.Equal(4, res.RemovedMessageCount);
            Assert.Empty(conv.Messages);
            Assert.Equal(1, res.RestoredFilesCount);
            Assert.Equal(1, res.DeletedFilesCount);
            Assert.Equal(1, res.SkippedBinaryCount);
            Assert.Single(res.FailedFiles);
            Assert.Contains("../outside.txt", res.FailedFiles[0]);
            Assert.Equal("v0", File.ReadAllText(appFile));
            Assert.False(File.Exists(newFile));
            Assert.True(File.Exists(binFile));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ConversationRewindHelper_DeletesNewBinaryAndPrunesEmptyDirsAndRestoresReadOnlyAndSingleFileRevert()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_rewind_ext_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var nestedDir = Path.Combine(temp, "generated", "sub");
            Directory.CreateDirectory(nestedDir);
            var keepDir = Path.Combine(temp, "keep");
            Directory.CreateDirectory(keepDir);
            var keepFile = Path.Combine(keepDir, "stay.txt");
            File.WriteAllText(keepFile, "stay");

            var newTextInNested = Path.Combine(nestedDir, "notes.md");
            var newBinaryInKeep = Path.Combine(keepDir, "added.png");
            var existingBinary = Path.Combine(temp, "existing.png");
            var readOnlyFile = Path.Combine(temp, "readonly.txt");
            File.WriteAllText(newTextInNested, "hello");
            File.WriteAllBytes(newBinaryInKeep, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);
            File.WriteAllBytes(existingBinary, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x02]);
            File.WriteAllText(readOnlyFile, "modified");
            File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);

            var conv = new ConversationRecord
            {
                Messages =
                [
                    new ChatMessage { Id = "u1", Role = "user", Content = "Make changes" },
                    new ChatMessage
                    {
                        Id = "a1",
                        Role = "assistant",
                        Content = "Done",
                        FileDiffs =
                        [
                            new FileDiffRecord { RelativePath = "generated/sub/notes.md", BeforeContent = "", AfterContent = "hello", UnifiedDiff = "@@ -0,0 +1 @@\n+hello", IsNewFile = true },
                            new FileDiffRecord { RelativePath = "keep/added.png", UnifiedDiff = "--- binary file changed ---", IsNewFile = true },
                            new FileDiffRecord { RelativePath = "existing.png", UnifiedDiff = "--- binary file changed ---", IsNewFile = false },
                            new FileDiffRecord { RelativePath = "readonly.txt", BeforeContent = "original", AfterContent = "modified", UnifiedDiff = "@@ -1 +1 @@\n-original\n+modified", IsNewFile = false }
                        ]
                    }
                ]
            };

            var checkpoints = ConversationRewindHelper.BuildCheckpoints(conv);
            Assert.Single(checkpoints);
            Assert.Equal(3, checkpoints[0].RevertibleFileCount);
            Assert.Equal(1, checkpoints[0].BinaryFileCount);

            var res = ConversationRewindHelper.Rewind(conv, 0, revertWorkspaceFiles: true, workspaceRoot: temp);
            Assert.True(res.Success);
            Assert.Equal(1, res.RestoredFilesCount);
            Assert.Equal(2, res.DeletedFilesCount);
            Assert.Equal(1, res.SkippedBinaryCount);
            Assert.Empty(res.FailedFiles);
            Assert.Single(res.RestoredFilePaths);
            Assert.Equal(2, res.DeletedFilePaths.Count);

            Assert.Equal("original", File.ReadAllText(readOnlyFile));
            Assert.False(File.Exists(newTextInNested));
            Assert.False(File.Exists(newBinaryInKeep));
            Assert.True(File.Exists(existingBinary));
            Assert.False(Directory.Exists(nestedDir));
            Assert.False(Directory.Exists(Path.Combine(temp, "generated")));
            Assert.True(Directory.Exists(keepDir));
            Assert.True(File.Exists(keepFile));
            Assert.True(Directory.Exists(temp));

            // Uji RevertSingleDiff langsung di folder non-Git
            var targetFile = Path.Combine(temp, "single.txt");
            File.WriteAllText(targetFile, "after");
            var modDiff = new FileDiffRecord { RelativePath = "single.txt", BeforeContent = "before", AfterContent = "after", IsNewFile = false };
            var modRes = ConversationRewindHelper.RevertSingleDiff(modDiff, temp);
            Assert.True(modRes.Success);
            Assert.True(modRes.RestoredFile);
            Assert.Equal("before", File.ReadAllText(targetFile));

            var newSingle = Path.Combine(temp, "tmp_dir", "new_single.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(newSingle)!);
            File.WriteAllText(newSingle, "temp");
            var newDiff = new FileDiffRecord { RelativePath = "tmp_dir/new_single.txt", BeforeContent = "", AfterContent = "temp", IsNewFile = true };
            var newRes = ConversationRewindHelper.RevertSingleDiff(newDiff, temp);
            Assert.True(newRes.Success);
            Assert.True(newRes.DeletedFile);
            Assert.False(File.Exists(newSingle));
            Assert.False(Directory.Exists(Path.Combine(temp, "tmp_dir")));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                foreach (var f in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Fact]
    public void ProviderRouter_RecordUsage_SkipsAccountBasedProvidersAndRecordsByokOnly()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryondesk_usage_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var redactor = new SecretRedactor();
            var store = new WorkspaceStore(paths, redactor);
            var log = new AppLogService(paths, redactor);
            using var http = new HttpClient();
            var router = new ProviderRouter(http, store, log);

            var agyProvider = new ProviderConfig { Id = "antigravity-cli", Name = "Antigravity CLI", Kind = ProviderKind.AntigravityCli };
            var copilotProvider = new ProviderConfig { Id = "github-copilot", Name = "GitHub Copilot", Kind = ProviderKind.GitHubModels };
            var openRouterProvider = new ProviderConfig { Id = "openrouter", Name = "OpenRouter", Kind = ProviderKind.OpenRouter };
            var model = new ModelDescriptor { Id = "openai/gpt-4o-mini", InputPricePerMillion = 0.15, OutputPricePerMillion = 0.60 };

            router.RecordUsage(agyProvider, null, "gemini-4-neon", new TokenUsage { InputTokens = 500, OutputTokens = 250 });
            router.RecordUsage(copilotProvider, null, "auto", new TokenUsage { InputTokens = 800, OutputTokens = 400 });
            router.RecordUsage(openRouterProvider, model, "openai/gpt-4o-mini", new TokenUsage { InputTokens = 1000, OutputTokens = 500 });

            var summary = store.LoadUsage();
            Assert.Single(summary.Entries);
            Assert.Equal("openrouter", summary.Entries[0].ProviderId);
            Assert.Equal(1, summary.TotalRequests);
            Assert.Equal(1500, summary.TotalTokens);
            Assert.True(summary.TotalEstimatedCostUsd > 0);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
