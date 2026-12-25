using System.Diagnostics;
using System.Text.Json.Nodes;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class BugFixesVerificationTests
{
    [Fact]
    public async Task WorkspaceTools_RejectsPathsEscapingWorkspaceRoot()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_wsroot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(temp, "src/file.txt", out var validPath, out _));
            Assert.StartsWith(Path.GetFullPath(temp), validPath, StringComparison.OrdinalIgnoreCase);

            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(temp, Path.Combine(temp, "nested", "a.txt"), out _, out _));

            // Traversal ../ keluar workspace harus ditolak
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, "../outside.txt", out _, out var err1));
            Assert.Contains("outside", err1, StringComparison.OrdinalIgnoreCase);

            // Absolute path keluar workspace harus ditolak
            var outsideAbs = Path.GetFullPath(Path.Combine(temp, "..", "system-secret.txt"));
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, outsideAbs, out _, out _));

            // Jebakan sibling prefix (mis. C:\tmp\proj vs C:\tmp\proj2\x.txt) harus ditolak
            var siblingPrefix = temp.TrimEnd(Path.DirectorySeparatorChar) + "2" + Path.DirectorySeparatorChar + "x.txt";
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, siblingPrefix, out _, out _));

            var tools = new WorkspaceTools(new SecretRedactor());
            var readRes = await tools.ExecuteAsync("read_file", """{"path":"../outside.txt"}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.True(readRes.IsError);
            Assert.Equal("Access denied", readRes.Summary);

            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"../pwned.txt","content":"nope"}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.True(writeRes.IsError);
            Assert.Equal("Access denied", writeRes.Summary);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task GitHubUpdateService_RejectsUpdateWhenSha256AssetIsMissing()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_upd_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var log = new AppLogService(paths, new SecretRedactor());
            using var http = new HttpClient();
            var updater = new GitHubUpdateService(http, paths, log);

            var info = new UpdateInfo
            {
                CurrentVersion = "1.0.0",
                LatestVersion = "1.1.0",
                IsUpdateAvailable = true,
                ExeDownloadUrl = "https://example.invalid/KryonDesk.exe",
                Sha256DownloadUrl = string.Empty
            };

            var result = await updater.DownloadAndPrepareUpdateAsync(info);
            Assert.False(result.Success);
            Assert.Null(result.ScriptPath);
            Assert.Contains("sha256", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(paths.UpdatesDirectory));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "~")]
    [InlineData("", "~")]
    [InlineData("~", "~")]
    [InlineData("~/my project", "~/'my project'")]
    [InlineData("/var/my app/dir", "'/var/my app/dir'")]
    [InlineData("/opt/it's here", "'/opt/it'\"'\"'s here'")]
    public void WorkspaceTools_QuotePosixRemotePath_HandlesSpacesAndQuotes(string? input, string expected)
    {
        Assert.Equal(expected, WorkspaceTools.QuotePosixRemotePath(input));
    }

    [Fact]
    public void WorkspaceTools_BuildSshStartInfo_UsesArgumentListWithSafeQuoting()
    {
        var host = new SshHostConfig
        {
            Host = "example.com",
            Username = "dev",
            Port = 2222,
            IdentityFile = "C:/keys/my key.pem",
            DefaultRemotePath = "/srv/my app"
        };

        var psi = WorkspaceTools.BuildSshStartInfo(host, "ls -la");
        Assert.Equal("ssh", psi.FileName);
        Assert.Contains("-i", psi.ArgumentList);
        Assert.Contains("C:/keys/my key.pem", psi.ArgumentList);
        Assert.Contains("dev@example.com", psi.ArgumentList);
        Assert.Equal("cd '/srv/my app' && ls -la", psi.ArgumentList[^1]);
    }

    [Fact]
    public async Task WorkspaceTools_SearchFiles_RegexTimeoutPreventsHanging()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_regex_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // Pola backtracking berat (a+)+$ terhadap baris panjang tanpa akhiran 'a'
            var file = Path.Combine(temp, "sample.txt");
            File.WriteAllText(file, new string('a', 60) + "!");

            var tools = new WorkspaceTools(new SecretRedactor());
            var sw = Stopwatch.StartNew();
            var res = await tools.ExecuteAsync("search_files", """{"query":"(a+)+$","is_regex":true}""", temp, HostMode.Local, null, CancellationToken.None);
            sw.Stop();

            Assert.False(res.IsError);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Regex search took too long: {sw.Elapsed}");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task McpClientService_DrainsLargeStderrWithoutDeadlock()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var log = new AppLogService(paths, new SecretRedactor());
            using var http = new HttpClient();
            var mcp = new McpClientService(http, log);

            // Tulis >24 KB ke stderr sebelum merespons JSON-RPC initialize & tools/list
            var script = """
                [Console]::Error.WriteLine(('E' * 24576))
                $null = [Console]::In.ReadLine()
                [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2024-11-05","capabilities":{},"serverInfo":{"name":"test","version":"1.0"}}}')
                $null = [Console]::In.ReadLine()
                $null = [Console]::In.ReadLine()
                [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"ping","description":"ok","inputSchema":{"type":"object"}}]}}')
                """;
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

            var plugin = new McpPluginConfig
            {
                Name = "stderr-test",
                Transport = McpTransport.Stdio,
                Command = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encoded}"
            };

            var (ok, tools, _) = await mcp.DiscoverToolsAsync(plugin);
            Assert.True(ok);
            Assert.Single(tools);
            Assert.Equal("ping", tools[0].Name);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void CopilotAcpClient_BuildMcpServersPayload_PreservesQuotedArgsAndEnv()
    {
        var args = CopilotAcpClient.SplitCommandLineArguments("--config \"C:\\My Folder\\cfg.json\" --note 'hello world' --flag");
        Assert.Equal(["--config", @"C:\My Folder\cfg.json", "--note", "hello world", "--flag"], args);

        var plugin = new McpPluginConfig
        {
            Name = "custom-mcp",
            Enabled = true,
            Transport = McpTransport.Stdio,
            Command = "node",
            Arguments = "\"C:\\My Tools\\server.js\" --mode 'strict'",
            ReadGroupDefault = ConnectorActionPermission.Allow,
            WriteDeleteGroupDefault = ConnectorActionPermission.Allow,
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["API_TOKEN"] = "secret-val",
                ["LOG_LEVEL"] = "debug",
                ["GH_TOKEN"] = "should-be-stripped"
            }
        };

        var payload = CopilotAcpClient.BuildMcpServersPayload([plugin]);
        Assert.Single(payload);
        var entry = payload[0]!.AsObject();
        var argsArr = entry["args"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal([@"C:\My Tools\server.js", "--mode", "strict"], argsArr);

        var envArr = entry["env"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "API_TOKEN" && e["value"]!.GetValue<string>() == "secret-val");
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "LOG_LEVEL" && e["value"]!.GetValue<string>() == "debug");
        // Token GitHub selalu dikosongkan untuk proses MCP non-bridge (BUG-T27)
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "GH_TOKEN" && e["value"]!.GetValue<string>() == string.Empty);
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "COPILOT_GITHUB_TOKEN" && e["value"]!.GetValue<string>() == string.Empty);
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            if (!Directory.Exists(path)) return;
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 4) return;
                Thread.Sleep(40);
            }
        }
    }

    [Fact]
    public async Task GitService_RunGitAsync_KillsProcessAndReturnsCleanlyOnCancellation()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_gitcancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var (code, _, stderr) = await KryonDesk.Core.Git.GitService.RunGitAsync(temp, "status", cts.Token);
            Assert.Equal(-1, code);
            Assert.Contains("cancelled", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public async Task WorkspaceTools_ExecuteGitAsync_ReturnsCleanErrorOnCancellation()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_wsgitcancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var tools = new WorkspaceTools(new SecretRedactor());
            var outcome = await tools.ExecuteAsync("git_status", "{}", temp, HostMode.Local, null, cts.Token);
            Assert.True(outcome.IsError);
            Assert.Contains("cancelled", outcome.Output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public async Task WorkspaceTools_RemoteWriteAbortsWhenReadReturnsPermissionError()
    {
        var fakeSsh = new FakeSshClient
        {
            ReadResult = (Handled: true, Exists: true, Content: string.Empty, Error: "Permission denied")
        };
        using var tools = new WorkspaceTools(new SecretRedactor(), fakeSsh);
        var sshHost = new SshHostConfig { Name = "prod", Host = "example.test", Username = "ubuntu" };

        var outcome = await tools.ExecuteAsync(
            "write_file",
            """{"path":"config.yml","content":"overwritten"}""",
            string.Empty,
            HostMode.Ssh,
            sshHost,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("Aborted write", outcome.Output);
        Assert.False(fakeSsh.WriteCalled);
    }

    [Fact]
    public async Task WorkspaceTools_SshModeNeverFallsBackToLocalWorkspaceFiles()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_ssh_nofb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var localFile = Path.Combine(temp, "secret.txt");
            File.WriteAllText(localFile, "LOCAL_CONTENT");

            var fakeSsh = new FakeSshClient
            {
                ReadResult = (Handled: false, Exists: false, Content: string.Empty, Error: string.Empty),
                WriteResult = (Handled: false, Error: string.Empty),
                ListResult = (Handled: false, Items: [], Error: string.Empty)
            };
            using var tools = new WorkspaceTools(new SecretRedactor(), fakeSsh);
            var sshHost = new SshHostConfig { Name = "remote-box", Host = "remote.example.test", Username = "dev" };

            var readRes = await tools.ExecuteAsync("read_file", """{"path":"secret.txt"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"secret.txt","content":"MUTATED"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var editRes = await tools.ExecuteAsync("edit_file", """{"path":"secret.txt","target":"LOCAL","replacement":"HACKED"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var listRes = await tools.ExecuteAsync("list_directory", "{}", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var searchRes = await tools.ExecuteAsync("search_files", """{"query":"LOCAL"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);

            Assert.True(readRes.IsError);
            Assert.True(writeRes.IsError);
            Assert.True(editRes.IsError);
            Assert.True(listRes.IsError);
            Assert.True(searchRes.IsError);
            Assert.Equal("LOCAL_CONTENT", File.ReadAllText(localFile));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void UnifiedDiffBuilder_DoesNotCountPhantomLineForTrailingNewline()
    {
        var created = UnifiedDiffBuilder.Build("new.txt", "/tmp/new.txt", string.Empty, "line1\nline2\n", isNewFile: true);
        Assert.Equal(2, created.AddedLines);
        Assert.Equal(0, created.RemovedLines);

        var deleted = UnifiedDiffBuilder.Build("old.txt", "/tmp/old.txt", "line1\n", string.Empty, isNewFile: false);
        Assert.Equal(0, deleted.AddedLines);
        Assert.Equal(1, deleted.RemovedLines);
    }

    [Fact]
    public void GitHubUpdateService_CleanupLeftoverBackups_RemovesBakAndStaleArtifacts()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_cleanup_" + Guid.NewGuid().ToString("N"));
        var updatesDir = Path.Combine(temp, "data", "updates");
        Directory.CreateDirectory(updatesDir);
        try
        {
            var fakeExe = Path.Combine(temp, "KryonDesk.exe");
            var fakeBak = fakeExe + ".bak";
            var staleScript = Path.Combine(updatesDir, "apply-update.ps1");
            File.WriteAllText(fakeExe, "new");
            File.WriteAllText(fakeBak, "old");
            File.WriteAllText(staleScript, "# script");
            File.SetLastWriteTimeUtc(staleScript, DateTime.UtcNow.AddMinutes(-10));

            GitHubUpdateService.CleanupLeftoverBackups(fakeExe, updatesDir);

            Assert.True(File.Exists(fakeExe));
            Assert.False(File.Exists(fakeBak));
            Assert.False(File.Exists(staleScript));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgentActivityFormatter_FormatsDurationCleanFileNameAndCommands()
    {
        Assert.Equal("5.9s", AgentActivityFormatter.FormatDuration(5.9));
        Assert.Equal("1m", AgentActivityFormatter.FormatDuration(60));
        Assert.Equal("4m 5s", AgentActivityFormatter.FormatDuration(245.1));

        var rawJson = """{"path":"C:\\EnvStackUI\\www\\apps_build\\KryonDesk\\src\\KryonDesk.Core\\Providers\\ResilientHttpHandler.cs"}""";
        var summary = AgentActivityFormatter.CleanStepSummary("Viewing ryonDesk.Core/Providers/ResilientHttpHandler.cs", AgentStepKind.Read, rawJson);
        Assert.Equal("Viewing ResilientHttpHandler.cs", summary);

        Assert.Equal("Checked git diff", AgentActivityFormatter.CleanStepSummary("git --no-pager diff -- src/KryonDesk.Core/Agent/UnifiedDiffBuilder.cs", AgentStepKind.Git));
        Assert.Equal("Ran dotnet test", AgentActivityFormatter.CleanStepSummary("Set-Location 'C:\\proj'; dotnet test --nologo", AgentStepKind.Command));
    }

    [Fact]
    public async Task WorkspaceTools_BlocksDirectoryJunctionEscapingWorkspace_AndSkipsDuringSearch()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "kryon_junc_" + Guid.NewGuid().ToString("N"));
        var workspaceDir = Path.Combine(baseDir, "workspace");
        var outsideDir = Path.Combine(baseDir, "outside");
        var junctionDir = Path.Combine(workspaceDir, "linked-outside");

        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(workspaceDir, "safe.txt"), "safe marker token");
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "OUTSIDE_SECRET_MARKER");

        try
        {
            // Buat NTFS directory junction di Windows (tidak butuh hak admin)
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(junctionDir);
            psi.ArgumentList.Add(outsideDir);

            using (var proc = Process.Start(psi)!)
            {
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode);
            }

            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(workspaceDir, "linked-outside/secret.txt", out _, out var err));
            Assert.Contains("Access denied", err, StringComparison.OrdinalIgnoreCase);

            var tools = new WorkspaceTools(new SecretRedactor());
            var readRes = await tools.ExecuteAsync("read_file", """{"path":"linked-outside/secret.txt"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.True(readRes.IsError);
            Assert.Equal("Access denied", readRes.Summary);

            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"linked-outside/pwned.txt","content":"bad"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.True(writeRes.IsError);
            Assert.False(File.Exists(Path.Combine(outsideDir, "pwned.txt")));

            var enumerated = WorkspaceTools.EnumerateWorkspaceFiles(workspaceDir).ToList();
            Assert.Single(enumerated);
            Assert.EndsWith("safe.txt", enumerated[0], StringComparison.OrdinalIgnoreCase);

            var searchRes = await tools.ExecuteAsync("search_files", """{"query":"OUTSIDE_SECRET_MARKER"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.False(searchRes.IsError);
            Assert.Equal("No matches found.", searchRes.Output);
        }
        finally
        {
            // Hapus junction sebelum menghapus folder induk agar tidak menyentuh target
            if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir, recursive: false);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceTools_ReadFile_StreamsBoundedRangeAndTruncatesHugeSingleLine()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_read_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var multiLinePath = Path.Combine(temp, "lines.txt");
            File.WriteAllLines(multiLinePath, Enumerable.Range(1, 50).Select(i => $"line-{i}-payload"));

            var tools = new WorkspaceTools(new SecretRedactor());
            var slice = await tools.ExecuteAsync("read_file", """{"path":"lines.txt","start_line":3,"end_line":5}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(slice.IsError);
            Assert.Equal("#L3-5", slice.LineRange);
            Assert.Contains("3: line-3-payload", slice.Output);
            Assert.Contains("5: line-5-payload", slice.Output);
            Assert.DoesNotContain("2: line-2-payload", slice.Output);
            Assert.DoesNotContain("6: line-6-payload", slice.Output);

            // File 2 MB tanpa newline harus dipotong bersih di batas 32.000 karakter tanpa membaca seluruh file ke string besar
            var hugeSingleLine = Path.Combine(temp, "huge.min.js");
            using (var sw = new StreamWriter(hugeSingleLine, false, new System.Text.UTF8Encoding(false)))
            {
                var chunk = new string('a', 65_536);
                for (var i = 0; i < 32; i++) sw.Write(chunk);
            }

            var hugeRes = await tools.ExecuteAsync("read_file", """{"path":"huge.min.js"}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.False(hugeRes.IsError);
            Assert.EndsWith("...[truncated]", hugeRes.Output);
            Assert.True(hugeRes.Output.Length <= 32_050);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AcpUpdateGuard_BlocksForeignSessionsAndSubagentTextLeakage()
    {
        using var mainText = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"main-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello main"}}}
            """);
        Assert.False(AcpUpdateGuard.ShouldIgnoreSessionUpdate(mainText.RootElement, "main-1", "text"));

        using var foreignSession = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"child-2","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Subagent text"}}}
            """);
        Assert.True(AcpUpdateGuard.ShouldIgnoreSessionUpdate(foreignSession.RootElement, "main-1", "text"));
        Assert.True(AcpUpdateGuard.ShouldIgnoreSessionUpdate(foreignSession.RootElement, "main-1", "tool"));

        using var parentToolLeak = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"main-1","update":{"sessionUpdate":"agent_message_chunk","parentToolCallId":"tc-review-1","content":{"type":"text","text":"## Issue 1"}}}
            """);
        Assert.True(AcpUpdateGuard.ShouldIgnoreSessionUpdate(parentToolLeak.RootElement, "main-1", "text"));

        using var metaSubagentLeak = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"main-1","update":{"sessionUpdate":"agent_thought_chunk","_meta":{"copilot":{"isSubagent":true}},"content":{"type":"text","text":"Internal thought"}}}
            """);
        Assert.True(AcpUpdateGuard.ShouldIgnoreSessionUpdate(metaSubagentLeak.RootElement, "main-1", "thought"));

        using var toolCallIdOnText = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"main-1","update":{"sessionUpdate":"agent_message_chunk","toolCallId":"tc-sub","content":{"type":"text","text":"Draft"}}}
            """);
        Assert.True(AcpUpdateGuard.ShouldIgnoreSessionUpdate(toolCallIdOnText.RootElement, "main-1", "text"));

        // Tool call normal di sesi utama tetap diizinkan meskipun membawa toolCallId
        using var normalTool = System.Text.Json.JsonDocument.Parse("""
            {"sessionId":"main-1","update":{"sessionUpdate":"tool_call","toolCallId":"tc-1","title":"Read file"}}
            """);
        Assert.False(AcpUpdateGuard.ShouldIgnoreSessionUpdate(normalTool.RootElement, "main-1", "tool"));
    }

    [Fact]
    public async Task WorkspaceTools_BlocksNtfsHardLinkEscapingWorkspace_AllowsIntraWorkspaceHardLink()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "kryon_hlink_" + Guid.NewGuid().ToString("N"));
        var workspaceDir = Path.Combine(baseDir, "workspace");
        var outsideDir = Path.Combine(baseDir, "outside");
        var outsideSecret = Path.Combine(outsideDir, "secret.txt");
        var escapedHardLink = Path.Combine(workspaceDir, "leaked-hardlink.txt");
        var internalOriginal = Path.Combine(workspaceDir, "safe.txt");
        var internalHardLink = Path.Combine(workspaceDir, "safe-alias.txt");

        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(outsideSecret, "OUTSIDE_HARDLINK_SECRET");
        File.WriteAllText(internalOriginal, "INTERNAL_SAFE_CONTENT");

        static void CreateHardLink(string linkPath, string targetPath)
        {
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/H");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi)!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }

        try
        {
            CreateHardLink(escapedHardLink, outsideSecret);
            CreateHardLink(internalHardLink, internalOriginal);

            // Hard link ke file di luar workspace wajib ditolak pada semua operasi sensitif
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(workspaceDir, "leaked-hardlink.txt", out _, out var err));
            Assert.Contains("hard-linked", err, StringComparison.OrdinalIgnoreCase);

            var tools = new WorkspaceTools(new SecretRedactor());
            var readRes = await tools.ExecuteAsync("read_file", """{"path":"leaked-hardlink.txt"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.True(readRes.IsError);
            Assert.Equal("Access denied", readRes.Summary);

            var editRes = await tools.ExecuteAsync("edit_file", """{"path":"leaked-hardlink.txt","target":"OUTSIDE","replacement":"PWNED"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.True(editRes.IsError);
            Assert.Equal("OUTSIDE_HARDLINK_SECRET", File.ReadAllText(outsideSecret));

            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"leaked-hardlink.txt","content":"overwritten"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.True(writeRes.IsError);
            Assert.Equal("OUTSIDE_HARDLINK_SECRET", File.ReadAllText(outsideSecret));

            var enumerated = WorkspaceTools.EnumerateWorkspaceFiles(workspaceDir).Select(Path.GetFileName).ToList();
            Assert.DoesNotContain("leaked-hardlink.txt", enumerated);
            Assert.Contains("safe.txt", enumerated);
            Assert.Contains("safe-alias.txt", enumerated);

            var searchRes = await tools.ExecuteAsync("search_files", """{"query":"OUTSIDE_HARDLINK_SECRET"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.False(searchRes.IsError);
            Assert.Equal("No matches found.", searchRes.Output);

            // Hard link internal yang seluruh tautannya berada di dalam workspace tetap diizinkan
            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(workspaceDir, "safe-alias.txt", out _, out _));
            var safeRead = await tools.ExecuteAsync("read_file", """{"path":"safe-alias.txt"}""", workspaceDir, HostMode.Local, null, CancellationToken.None);
            Assert.False(safeRead.IsError);
            Assert.Contains("INTERNAL_SAFE_CONTENT", safeRead.Output);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void ConversationContextGuard_LocksWorkspaceMutationsDuringGeneration()
    {
        Assert.True(ConversationContextGuard.CanMutateWorkspaceContext(isGenerating: false));
        Assert.False(ConversationContextGuard.CanMutateWorkspaceContext(isGenerating: true));

        Assert.True(ConversationContextGuard.ShouldSyncConversationProject("conv-1", null));
        Assert.False(ConversationContextGuard.ShouldSyncConversationProject("conv-1", "conv-1"));
        Assert.True(ConversationContextGuard.ShouldSyncConversationProject("conv-2", "conv-1"));
        Assert.False(ConversationContextGuard.ShouldSyncConversationProject("", "conv-1"));
    }

    [Fact]
    public void AcpSubagentOutputFilter_StripsLeakedFinalAnswerAcrossChunks_AndPreservesCodeFences()
    {
        var filter = new AcpSubagentOutputFilter();
        var chunks = new[]
        {
            "<final_",
            "answer>\nD:/Aplikasi/KryonDesk/data/projects.json:20-25\nD:/Aplikasi/KryonDesk/data/logs/kryondesk.log:1-32\n</final",
            "_answer>Ada alternatif yang lebih ringan.\n\n```xml\n<final_answer>contoh di dalam code block</final_answer>\n```\nSelesai."
        };

        var sb = new System.Text.StringBuilder();
        foreach (var chunk in chunks)
        {
            sb.Append(filter.ProcessDelta(chunk));
        }
        sb.Append(filter.Flush());

        var result = sb.ToString();
        Assert.StartsWith("Ada alternatif yang lebih ringan.", result);
        Assert.DoesNotContain("projects.json:20-25", result);
        Assert.Contains("<final_answer>contoh di dalam code block</final_answer>", result);
        Assert.EndsWith("Selesai.", result);
    }

    [Fact]
    public void CopilotCliBinaryService_IsNewerVersion_ComparesSemVerCorrectly()
    {
        Assert.True(KryonDesk.Core.Copilot.CopilotCliBinaryService.IsNewerVersion("1.2.0", "1.1.9"));
        Assert.False(KryonDesk.Core.Copilot.CopilotCliBinaryService.IsNewerVersion("1.1.9", "1.1.9"));
        Assert.False(KryonDesk.Core.Copilot.CopilotCliBinaryService.IsNewerVersion("1.1.8", "1.1.9"));
        Assert.False(KryonDesk.Core.Copilot.CopilotCliBinaryService.IsNewerVersion("", "1.1.9"));
    }

    private sealed class FakeSshClient : ISshSessionClient
    {
        public (bool Handled, bool Exists, string Content, string Error) ReadResult { get; set; }
        public (bool Handled, string Error) WriteResult { get; set; } = (true, string.Empty);
        public (bool Handled, List<string> Items, string Error) ListResult { get; set; } = (true, [], string.Empty);
        public bool WriteCalled { get; private set; }

        public Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(SshHostConfig host, string command, CancellationToken ct = default)
            => Task.FromResult((false, -1, string.Empty, string.Empty));

        public Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(SshHostConfig host, string remotePath, CancellationToken ct = default)
            => Task.FromResult(ReadResult);

        public Task<(bool Handled, string Error)> TryWriteFileAsync(SshHostConfig host, string remotePath, string content, CancellationToken ct = default)
        {
            WriteCalled = true;
            return Task.FromResult(WriteResult);
        }

        public Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(SshHostConfig host, string remotePath, CancellationToken ct = default)
            => Task.FromResult(ListResult);

        public void Dispose() { }
    }
}
