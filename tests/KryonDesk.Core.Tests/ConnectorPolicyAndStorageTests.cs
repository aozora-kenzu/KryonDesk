using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ConnectorPolicyAndStorageTests : IDisposable
{
    private readonly string _tempDir;

    public ConnectorPolicyAndStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-conn-{Guid.NewGuid():N}");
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

    private static List<ConnectorActionDefinition> CreateSampleActions() =>
    [
        new() { Name = "list_repositories", Category = ConnectorActionCategory.Read },
        new() { Name = "get_file_contents", Category = ConnectorActionCategory.Read },
        new() { Name = "create_branch", Category = ConnectorActionCategory.WriteDelete },
        new() { Name = "create_or_update_file", Category = ConnectorActionCategory.WriteDelete },
        new() { Name = "delete_file", Category = ConnectorActionCategory.WriteDelete }
    ];

    [Fact]
    public void GroupPermission_BecomesCustomWhenSingleChildDiffers_AndResetsWhenRootChanged()
    {
        var actions = CreateSampleActions();
        var config = new ConnectorConfig
        {
            Id = "github",
            ReadGroupDefault = ConnectorActionPermission.Allow,
            WriteDeleteGroupDefault = ConnectorActionPermission.Allow
        };

        Assert.Equal(ConnectorGroupPermission.Allow, ConnectorPolicyEvaluator.GetGroupPermission(config, actions, ConnectorActionCategory.WriteDelete));

        // Ubah satu aksi anak -> akar Write / delete otomatis menjadi Custom
        var deleteFile = actions.Single(a => a.Name == "delete_file");
        ConnectorPolicyEvaluator.SetActionPermission(config, actions, deleteFile, ConnectorActionPermission.Ask);

        Assert.Equal(ConnectorGroupPermission.Custom, ConnectorPolicyEvaluator.GetGroupPermission(config, actions, ConnectorActionCategory.WriteDelete));
        Assert.Equal(ConnectorActionPermission.Allow, ConnectorPolicyEvaluator.GetEffectivePermission(config, actions.Single(a => a.Name == "create_branch")));
        Assert.Equal(ConnectorActionPermission.Ask, ConnectorPolicyEvaluator.GetEffectivePermission(config, deleteFile));

        // Ubah akar Write / delete menjadi Ask -> seluruh aksi anak diseragamkan kembali
        ConnectorPolicyEvaluator.SetGroupPermission(config, actions, ConnectorActionCategory.WriteDelete, ConnectorActionPermission.Ask);

        Assert.Equal(ConnectorGroupPermission.Ask, ConnectorPolicyEvaluator.GetGroupPermission(config, actions, ConnectorActionCategory.WriteDelete));
        Assert.Empty(config.ActionOverrides);
        Assert.All(actions.Where(a => a.Category == ConnectorActionCategory.WriteDelete),
            a => Assert.Equal(ConnectorActionPermission.Ask, ConnectorPolicyEvaluator.GetEffectivePermission(config, a)));
    }

    [Fact]
    public void GroupPermission_NormalizesBackToUniformWhenLastDifferentChildAligned()
    {
        var actions = CreateSampleActions();
        var config = new ConnectorConfig
        {
            Id = "github",
            WriteDeleteGroupDefault = ConnectorActionPermission.Ask
        };

        foreach (var act in actions.Where(a => a.Category == ConnectorActionCategory.WriteDelete))
        {
            ConnectorPolicyEvaluator.SetActionPermission(config, actions, act, ConnectorActionPermission.Allow);
        }

        Assert.Equal(ConnectorGroupPermission.Allow, ConnectorPolicyEvaluator.GetGroupPermission(config, actions, ConnectorActionCategory.WriteDelete));
        Assert.Equal(ConnectorActionPermission.Allow, config.WriteDeleteGroupDefault);
        Assert.Empty(config.ActionOverrides);
    }

    [Fact]
    public void ConnectorPolicy_IsIndependentOfComposerMode_AskAlwaysPromptsAndOffHidesTool()
    {
        Assert.True(ConnectorPolicyEvaluator.RequiresUserApproval(ConnectorActionPermission.Ask));
        Assert.False(ConnectorPolicyEvaluator.RequiresUserApproval(ConnectorActionPermission.Allow));
        Assert.False(ConnectorPolicyEvaluator.RequiresUserApproval(ConnectorActionPermission.Off));

        Assert.True(ConnectorPolicyEvaluator.ShouldExposeTool(ConnectorActionPermission.Allow));
        Assert.True(ConnectorPolicyEvaluator.ShouldExposeTool(ConnectorActionPermission.Ask));
        Assert.False(ConnectorPolicyEvaluator.ShouldExposeTool(ConnectorActionPermission.Off));
    }

    [Fact]
    public void ClassifyMcpTool_UsesAnnotationsFirst_AndFailsClosedOtherwise()
    {
        Assert.Equal(ConnectorActionCategory.Read, ConnectorPolicyEvaluator.ClassifyMcpTool(new McpToolDefinition { Name = "custom_op", ReadOnlyHint = true }));
        Assert.Equal(ConnectorActionCategory.WriteDelete, ConnectorPolicyEvaluator.ClassifyMcpTool(new McpToolDefinition { Name = "get_secret", DestructiveHint = true }));
        Assert.Equal(ConnectorActionCategory.Read, ConnectorPolicyEvaluator.ClassifyMcpTool(new McpToolDefinition { Name = "list_records" }));
        Assert.Equal(ConnectorActionCategory.WriteDelete, ConnectorPolicyEvaluator.ClassifyMcpTool(new McpToolDefinition { Name = "purge_everything" }));
    }

    [Fact]
    public void WorkspaceStore_SavesEncryptedConnectorSecrets_AndRegistersWithSecretRedactor()
    {
        var paths = new PortablePaths(_tempDir);
        var redactor = new SecretRedactor();
        using var store = new WorkspaceStore(paths, redactor);

        const string rawToken = "cf_secret_test_token_9876543210";
        var list = new List<ConnectorConfig>
        {
            new()
            {
                Id = "cloudflare",
                Kind = ConnectorKind.Cloudflare,
                Name = "Cloudflare",
                IsInstalled = true,
                IsConnected = true,
                EncryptedSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["token"] = DpapiSecretStore.Encrypt(rawToken)
                }
            }
        };

        store.SaveConnectors(list);

        var rawJson = File.ReadAllText(paths.ConnectorsFile);
        Assert.DoesNotContain(rawToken, rawJson);
        Assert.Contains(DpapiSecretStore.Prefix, rawJson);
        Assert.Equal("Authorization: Bearer [REDACTED]", redactor.Redact($"Authorization: Bearer {rawToken}"));

        var reloaded = store.LoadConnectors();
        var item = Assert.Single(reloaded);
        Assert.Equal(rawToken, DpapiSecretStore.Decrypt(item.EncryptedSecrets["token"]));
    }
}
