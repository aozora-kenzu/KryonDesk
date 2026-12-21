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
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["API_TOKEN"] = "secret-val",
                ["LOG_LEVEL"] = "debug"
            }
        };

        var payload = CopilotAcpClient.BuildMcpServersPayload([plugin]);
        Assert.Single(payload);
        var entry = payload[0]!.AsObject();
        var argsArr = entry["args"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal([@"C:\My Tools\server.js", "--mode", "strict"], argsArr);

        var envArr = entry["env"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(2, envArr.Count);
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "API_TOKEN" && e["value"]!.GetValue<string>() == "secret-val");
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "LOG_LEVEL" && e["value"]!.GetValue<string>() == "debug");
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
