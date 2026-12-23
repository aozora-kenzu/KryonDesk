using KryonDesk.Core.Models;

namespace KryonDesk.Core.Connectors;

// Evaluator izin granular Connectors & MCP Plugins:
// - Independen dari Composer PermissionMode (Ask tetap meminta konfirmasi walau Composer di mode Turbo)
// - Akar grup (Read / Write / delete) otomatis menjadi Custom bila ada minimal 1 aksi yang berbeda
public static class ConnectorPolicyEvaluator
{
    private static readonly string[] ReadOnlyPrefixes =
    [
        "get_", "list_", "read_", "search_", "fetch_", "find_",
        "describe_", "inspect_", "view_", "check_", "verify_", "query_", "export_"
    ];

    public static ConnectorActionCategory ClassifyMcpTool(McpToolDefinition tool)
    {
        if (tool.DestructiveHint == true)
        {
            return ConnectorActionCategory.WriteDelete;
        }

        if (tool.ReadOnlyHint == true)
        {
            return ConnectorActionCategory.Read;
        }

        // Fail-closed: jika server MCP tidak memberi anotasi, hanya nama tool dengan prefiks baca-saja yang masuk Read
        var name = (tool.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name))
        {
            return ConnectorActionCategory.WriteDelete;
        }

        foreach (var prefix in ReadOnlyPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return ConnectorActionCategory.Read;
            }
        }

        return ConnectorActionCategory.WriteDelete;
    }

    public static ConnectorActionPermission GetEffectivePermission(
        ConnectorConfig config,
        ConnectorActionDefinition action)
        => GetEffectivePermission(
            config.ReadGroupDefault,
            config.WriteDeleteGroupDefault,
            config.ActionOverrides,
            action.Name,
            action.Category);

    public static ConnectorActionPermission GetEffectivePermission(
        McpPluginConfig plugin,
        McpToolDefinition tool)
        => GetEffectivePermission(
            plugin.ReadGroupDefault,
            plugin.WriteDeleteGroupDefault,
            plugin.ActionOverrides,
            tool.Name,
            ClassifyMcpTool(tool));

    public static ConnectorActionPermission GetEffectivePermission(
        ConnectorActionPermission readDefault,
        ConnectorActionPermission writeDeleteDefault,
        IReadOnlyDictionary<string, ConnectorActionPermission>? overrides,
        string actionName,
        ConnectorActionCategory category)
    {
        if (overrides is not null &&
            !string.IsNullOrWhiteSpace(actionName) &&
            overrides.TryGetValue(actionName, out var specific))
        {
            return specific;
        }

        return category == ConnectorActionCategory.Read ? readDefault : writeDeleteDefault;
    }

    public static ConnectorGroupPermission GetGroupPermission(
        ConnectorConfig config,
        IEnumerable<ConnectorActionDefinition> actions,
        ConnectorActionCategory category)
    {
        var groupActions = actions.Where(a => a.Category == category).ToList();
        if (groupActions.Count == 0)
        {
            var fallback = category == ConnectorActionCategory.Read
                ? config.ReadGroupDefault
                : config.WriteDeleteGroupDefault;
            return ToGroupPermission(fallback);
        }

        var first = GetEffectivePermission(config, groupActions[0]);
        for (var i = 1; i < groupActions.Count; i++)
        {
            if (GetEffectivePermission(config, groupActions[i]) != first)
            {
                return ConnectorGroupPermission.Custom;
            }
        }

        return ToGroupPermission(first);
    }

    public static ConnectorGroupPermission GetGroupPermission(
        McpPluginConfig plugin,
        ConnectorActionCategory category)
    {
        var groupTools = plugin.DiscoveredTools
            .Where(t => ClassifyMcpTool(t) == category)
            .ToList();

        if (groupTools.Count == 0)
        {
            var fallback = category == ConnectorActionCategory.Read
                ? plugin.ReadGroupDefault
                : plugin.WriteDeleteGroupDefault;
            return ToGroupPermission(fallback);
        }

        var first = GetEffectivePermission(plugin, groupTools[0]);
        for (var i = 1; i < groupTools.Count; i++)
        {
            if (GetEffectivePermission(plugin, groupTools[i]) != first)
            {
                return ConnectorGroupPermission.Custom;
            }
        }

        return ToGroupPermission(first);
    }

    // Mengubah dropdown akar grup menyeragamkan seluruh aksi di grup tersebut sekaligus
    public static void SetGroupPermission(
        ConnectorConfig config,
        IEnumerable<ConnectorActionDefinition> actions,
        ConnectorActionCategory category,
        ConnectorActionPermission permission)
    {
        if (category == ConnectorActionCategory.Read)
        {
            config.ReadGroupDefault = permission;
        }
        else
        {
            config.WriteDeleteGroupDefault = permission;
        }

        foreach (var action in actions.Where(a => a.Category == category))
        {
            config.ActionOverrides.Remove(action.Name);
        }
    }

    public static void SetGroupPermission(
        McpPluginConfig plugin,
        ConnectorActionCategory category,
        ConnectorActionPermission permission)
    {
        if (category == ConnectorActionCategory.Read)
        {
            plugin.ReadGroupDefault = permission;
        }
        else
        {
            plugin.WriteDeleteGroupDefault = permission;
        }

        foreach (var tool in plugin.DiscoveredTools.Where(t => ClassifyMcpTool(t) == category))
        {
            plugin.ActionOverrides.Remove(tool.Name);
        }
    }

    // Mengubah satu aksi; bila seluruh aksi di grup tersebut ternyata kembali seragam, rapikan otomatis
    public static void SetActionPermission(
        ConnectorConfig config,
        IEnumerable<ConnectorActionDefinition> allActions,
        ConnectorActionDefinition action,
        ConnectorActionPermission permission)
    {
        config.ActionOverrides[action.Name] = permission;
        NormalizeGroupIfUniform(config, allActions, action.Category);
    }

    public static void SetActionPermission(
        McpPluginConfig plugin,
        McpToolDefinition tool,
        ConnectorActionPermission permission)
    {
        var category = ClassifyMcpTool(tool);
        plugin.ActionOverrides[tool.Name] = permission;
        NormalizeGroupIfUniform(plugin, category);
    }

    private static void NormalizeGroupIfUniform(
        ConnectorConfig config,
        IEnumerable<ConnectorActionDefinition> allActions,
        ConnectorActionCategory category)
    {
        var groupActions = allActions.Where(a => a.Category == category).ToList();
        if (groupActions.Count == 0) return;

        var first = GetEffectivePermission(config, groupActions[0]);
        if (groupActions.All(a => GetEffectivePermission(config, a) == first))
        {
            SetGroupPermission(config, groupActions, category, first);
        }
    }

    private static void NormalizeGroupIfUniform(McpPluginConfig plugin, ConnectorActionCategory category)
    {
        var groupTools = plugin.DiscoveredTools.Where(t => ClassifyMcpTool(t) == category).ToList();
        if (groupTools.Count == 0) return;

        var first = GetEffectivePermission(plugin, groupTools[0]);
        if (groupTools.All(t => GetEffectivePermission(plugin, t) == first))
        {
            SetGroupPermission(plugin, category, first);
        }
    }

    // Independen dari Composer PermissionMode: Off disembunyikan, Ask selalu meminta konfirmasi walau Turbo aktif
    public static bool ShouldExposeTool(ConnectorActionPermission permission)
        => permission != ConnectorActionPermission.Off;

    public static bool RequiresUserApproval(ConnectorActionPermission permission)
        => permission == ConnectorActionPermission.Ask;

    private static ConnectorGroupPermission ToGroupPermission(ConnectorActionPermission permission) => permission switch
    {
        ConnectorActionPermission.Allow => ConnectorGroupPermission.Allow,
        ConnectorActionPermission.Off => ConnectorGroupPermission.Off,
        _ => ConnectorGroupPermission.Ask
    };
}
