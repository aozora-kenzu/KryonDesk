using System.Text.Json;

namespace KryonDesk.Core.Agent;

// Filter pelindung untuk mencegah notifikasi ACP session/update dari sesi asing atau sub-agent bocor ke chat utama
public static class AcpUpdateGuard
{
    private static readonly HashSet<string> SubagentStringKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "parentToolCallId",
        "parent_tool_call_id",
        "parentToolUseId",
        "parent_tool_use_id",
        "parentSessionId",
        "parent_session_id",
        "childSessionId",
        "child_session_id",
        "subagentId",
        "subagent_id",
        "subAgentId",
        "subagentName",
        "subagent_name",
        "subAgentName",
        "subagentType",
        "subagent_type",
        "subAgentType",
        "agentId",
        "agent_id",
        "agentName",
        "agent_name",
        "taskId",
        "task_id"
    };

    private static readonly HashSet<string> SubagentBoolKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSubagent",
        "is_subagent",
        "isSubAgent",
        "subagent",
        "isChild",
        "is_child",
        "isBackground",
        "is_background",
        "background",
        "isInternal",
        "is_internal",
        "internal"
    };

    private static readonly HashSet<string> MetaContainerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "_meta",
        "meta",
        "metadata",
        "copilot",
        "github",
        "antigravity",
        "claudeCode",
        "subagent"
    };

    public static bool ShouldIgnoreSessionUpdate(JsonElement paramsEl, string? expectedSessionId, string parsedKind)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        var hasNestedUpdate = paramsEl.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object;
        var updateEl = hasNestedUpdate ? u : paramsEl;

        // 1. Tolak update dari sessionId berbeda (mis. child session / sub-agent session)
        if (!string.IsNullOrWhiteSpace(expectedSessionId))
        {
            var eventSessionId = ReadNonEmptyString(paramsEl, "sessionId");
            if (string.IsNullOrWhiteSpace(eventSessionId))
            {
                eventSessionId = ReadNonEmptyString(updateEl, "sessionId");
            }

            if (!string.IsNullOrWhiteSpace(eventSessionId) &&
                !eventSessionId.Equals(expectedSessionId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 2. Untuk text & thought chunk, cegah output sub-agent/child tool bocor ke stream balasan utama
        if (parsedKind is "text" or "thought")
        {
            if (HasSubagentMarkers(paramsEl, includeToolCallId: true, depth: 0) ||
                (hasNestedUpdate && HasSubagentMarkers(updateEl, includeToolCallId: true, depth: 0)))
            {
                return true;
            }

            if (IsNonUserAudience(updateEl))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSubagentMarkers(JsonElement obj, bool includeToolCallId, int depth)
    {
        if (obj.ValueKind != JsonValueKind.Object || depth > 3)
        {
            return false;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            var name = prop.Name;
            var val = prop.Value;

            if (val.ValueKind == JsonValueKind.String)
            {
                var str = val.GetString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    if (SubagentStringKeys.Contains(name))
                    {
                        return true;
                    }

                    if (includeToolCallId &&
                        (name.Equals("toolCallId", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("tool_call_id", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
            else if (val.ValueKind == JsonValueKind.True && SubagentBoolKeys.Contains(name))
            {
                return true;
            }
            else if (val.ValueKind == JsonValueKind.Object && MetaContainerKeys.Contains(name))
            {
                if (name.Equals("subagent", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (HasSubagentMarkers(val, includeToolCallId, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNonUserAudience(JsonElement updateEl)
    {
        if (updateEl.ValueKind != JsonValueKind.Object) return false;
        if (!updateEl.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!contentEl.TryGetProperty("annotations", out var annEl) || annEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!annEl.TryGetProperty("audience", out var audEl) || audEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var hasAny = false;
        var includesUser = false;
        foreach (var item in audEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            hasAny = true;
            if (string.Equals(item.GetString(), "user", StringComparison.OrdinalIgnoreCase))
            {
                includesUser = true;
            }
        }

        return hasAny && !includesUser;
    }

    private static string ReadNonEmptyString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return el.GetString()?.Trim() ?? string.Empty;
        }
        return string.Empty;
    }
}
