using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ConnectorRuntimeAndBridgeTests : IDisposable
{
    private readonly string _tempDir;

    public ConnectorRuntimeAndBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-bridge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private sealed class FakeConnectorProvider : IConnectorProvider
    {
        public int ExecuteCount { get; private set; }
        public string? LastAction { get; private set; }

        public ConnectorKind Kind => ConnectorKind.GitHub;
        public string DefaultId => "github";
        public string Name => "GitHub";
        public string Handle => "@GitHub";
        public string Description => "Fake GitHub connector for unit tests.";
        public string MarketplaceGroup => "Developer";
        public string IconName => "git-branch";
        public ConnectorAuthKind AuthKind => ConnectorAuthKind.ApiToken;

        public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
        [
            new() { Name = "list_repositories", Title = "List repos", Description = "Read repos", Category = ConnectorActionCategory.Read },
            new() { Name = "create_issue", Title = "Create issue", Description = "Create issue", Category = ConnectorActionCategory.WriteDelete },
            new() { Name = "delete_file", Title = "Delete file", Description = "Delete file", Category = ConnectorActionCategory.WriteDelete }
        ];

        public Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectorTestResult(true, "@tester", "Connected"));

        public Task<ConnectorExecutionResult> ExecuteActionAsync(
            ConnectorConfig config,
            string actionName,
            JsonObject arguments,
            CancellationToken cancellationToken = default)
        {
            ExecuteCount++;
            LastAction = actionName;
            return Task.FromResult(new ConnectorExecutionResult(false, $"Executed {actionName}"));
        }
    }

    [Fact]
    public void OAuthPkceHelper_GeneratesValidS256ChallengeAndLoopbackUri()
    {
        var (verifier, challenge) = OAuthPkceHelper.GeneratePkcePair();
        Assert.True(verifier.Length >= 40);
        Assert.DoesNotContain('=', verifier);
        Assert.DoesNotContain('+', verifier);
        Assert.DoesNotContain('/', verifier);

        var expectedChallenge = OAuthPkceHelper.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal(expectedChallenge, challenge);

        var port = OAuthPkceHelper.AllocateFreeLoopbackPort();
        Assert.InRange(port, 1024, 65535);
        var uri = OAuthPkceHelper.BuildLoopbackRedirectUri(port);
        Assert.StartsWith("http://", uri);
        Assert.EndsWith($":{port}/callback/", uri);
    }

    [Fact]
    public void ConnectorManager_LoadsFullBuiltInCatalog_AndFiltersOffActions()
    {
        var paths = new PortablePaths(_tempDir);
        using var store = new WorkspaceStore(paths, new SecretRedactor());
        using var http = new HttpClient();
        var manager = new ConnectorManagerService(http, store);

        var catalog = manager.LoadCatalogWithState();
        Assert.Equal(7, catalog.Count);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.GitHub);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.Cloudflare);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.Gmail);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.GoogleDrive);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.GoogleDocs);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.GoogleSheets);
        Assert.Contains(catalog, c => c.Kind == ConnectorKind.OneDrive);

        // Aktifkan GitHub, matikan delete_file (Off)
        var gh = catalog.Single(c => c.Kind == ConnectorKind.GitHub);
        gh.IsInstalled = true;
        gh.IsConnected = true;
        gh.Enabled = true;
        gh.ActionOverrides["delete_file"] = ConnectorActionPermission.Off;

        var exposed = manager.GetExposedTools(catalog);
        Assert.Contains(exposed, t => t.FullToolName == "conn_github__list_repositories");
        Assert.Contains(exposed, t => t.FullToolName == "conn_github__create_issue");
        Assert.DoesNotContain(exposed, t => t.FullToolName == "conn_github__delete_file");
    }

    [Fact]
    public async Task McpBridgeAndNamedPipe_EnforcesAskApprovalAndExecutesAllowDirectly()
    {
        var paths = new PortablePaths(_tempDir);
        using var store = new WorkspaceStore(paths, new SecretRedactor());
        using var http = new HttpClient();
        var fake = new FakeConnectorProvider();
        var manager = new ConnectorManagerService(http, store, [fake]);

        var cfg = ConnectorManagerService.CreateDefaultConfig(fake);
        cfg.IsInstalled = true;
        cfg.IsConnected = true;
        cfg.Enabled = true;
        cfg.ReadGroupDefault = ConnectorActionPermission.Allow;
        cfg.WriteDeleteGroupDefault = ConnectorActionPermission.Ask;
        cfg.ActionOverrides["delete_file"] = ConnectorActionPermission.Off;
        manager.SaveAll([cfg]);

        var approvalsRequested = new List<ConnectorApprovalRequest>();
        var allowNextApproval = false;

        await using var pipeServer = new ConnectorApprovalPipeServer((req, _) =>
        {
            approvalsRequested.Add(req);
            return Task.FromResult(allowNextApproval);
        });

        var bridge = new ConnectorMcpBridgeServer(manager, approvalPipeName: pipeServer.PipeName);

        // 1. tools/list hanya mengekspos list_repositories & create_issue (delete_file berstatus Off harus hilang)
        var listResp = await bridge.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}");
        var toolsArr = listResp?["result"]?["tools"] as JsonArray;
        Assert.NotNull(toolsArr);
        Assert.Equal(2, toolsArr!.Count);
        Assert.DoesNotContain(toolsArr, n => n?["name"]?.GetValue<string>() == "conn_github__delete_file");

        // 2. Allow action berjalan langsung tanpa approval pipe
        var readResp = await bridge.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"conn_github__list_repositories\",\"arguments\":{}}}");
        Assert.False(readResp?["result"]?["isError"]?.GetValue<bool>() ?? true);
        Assert.Empty(approvalsRequested);
        Assert.Equal(1, fake.ExecuteCount);

        // 3. Ask action ditolak user lewat pipe -> tidak dieksekusi
        allowNextApproval = false;
        var deniedResp = await bridge.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"conn_github__create_issue\",\"arguments\":{\"title\":\"Bug\"}}}");
        Assert.True(deniedResp?["result"]?["isError"]?.GetValue<bool>() ?? false);
        Assert.Single(approvalsRequested);
        Assert.Equal("create_issue", approvalsRequested[0].ActionName);
        Assert.Equal(1, fake.ExecuteCount);

        // 4. Ask action disetujui user lewat pipe -> dieksekusi
        allowNextApproval = true;
        var approvedResp = await bridge.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"conn_github__create_issue\",\"arguments\":{\"title\":\"Bug\"}}}");
        Assert.False(approvedResp?["result"]?["isError"]?.GetValue<bool>() ?? true);
        Assert.Equal(2, approvalsRequested.Count);
        Assert.Equal(2, fake.ExecuteCount);
        Assert.Equal("create_issue", fake.LastAction);
    }
}
