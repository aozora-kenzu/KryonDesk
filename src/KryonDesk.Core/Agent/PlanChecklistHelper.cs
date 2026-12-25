using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Parser dan normalisasi untuk live plan checklist (baik dari ACP sessionUpdate "plan", tool ACP seperti "Updated task steps", maupun tool BYOK "update_plan")
public static class PlanChecklistHelper
{
    public const int MaxPlanSteps = 20;

    private static readonly string[] PlanToolKeywords =
    [
        "update_steps",
        "update_plan",
        "todo_write",
        "todowrite",
        "manage_todo_list",
        "write_todos",
        "task steps",
        "update steps",
        "updated steps",
        "update plan",
        "updated plan",
        "plan checklist",
        "todo list"
    ];

    private static readonly string[] ArrayPropertyNames =
    [
        "steps",
        "entries",
        "todos",
        "tasks",
        "items"
    ];

    private static readonly string[] TitlePropertyNames =
    [
        "title",
        "content",
        "task",
        "description",
        "text",
        "label"
    ];

    private static readonly string[] StatusPropertyNames =
    [
        "status",
        "state"
    ];

    public static PlanStepStatus NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PlanStepStatus.Pending;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "done" or "completed" or "complete" or "finished" => PlanStepStatus.Done,
            "in_progress" or "in-progress" or "inprogress" or "running" or "active" => PlanStepStatus.InProgress,
            "skipped" or "cancelled" or "canceled" => PlanStepStatus.Skipped,
            "failed" or "error" => PlanStepStatus.Failed,
            _ => PlanStepStatus.Pending
        };
    }

    public static bool IsPlanToolName(string? nameOrTitle)
    {
        if (string.IsNullOrWhiteSpace(nameOrTitle))
        {
            return false;
        }

        var lower = nameOrTitle.Trim().ToLowerInvariant();
        foreach (var kw in PlanToolKeywords)
        {
            if (lower.Equals(kw, StringComparison.Ordinal) || lower.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryExtractPlanFromToolCall(
        string? title,
        string? kind,
        string? rawInput,
        string? rawOutput,
        out List<PlanStepItem> steps,
        out bool isPlanTool)
    {
        steps = [];
        isPlanTool = IsPlanToolName(title) || IsPlanToolName(kind) || HasPlanStepArrayShape(rawInput);
        if (!isPlanTool)
        {
            return false;
        }

        var hasArray = TryParseFromToolArguments(rawInput, out steps);
        if (!hasArray && !string.IsNullOrWhiteSpace(rawOutput))
        {
            hasArray = TryParseFromToolArguments(rawOutput, out steps);
        }

        // Kembalikan true hanya bila payload eksplisit membawa array plan (termasuk array kosong []),
        // sehingga event tool_call parsial tanpa rawInput tidak menghapus kartu plan aktif
        return hasArray;
    }

    public static List<PlanStepItem> ParseFromToolArguments(string? argumentsJson)
    {
        TryParseFromToolArguments(argumentsJson, out var result);
        return result;
    }

    public static bool TryParseFromToolArguments(string? argumentsJson, out List<PlanStepItem> result)
    {
        result = [];
        var root = ParseJsonNodeUnwrapped(argumentsJson);
        if (root is null)
        {
            return false;
        }

        JsonArray? arr = null;
        if (root is JsonObject obj)
        {
            arr = FindPropertyIgnoreCase(obj, ArrayPropertyNames) as JsonArray;
        }
        else if (root is JsonArray directArr)
        {
            arr = directArr;
        }

        if (arr is null)
        {
            return false;
        }

        foreach (var item in arr)
        {
            if (result.Count >= MaxPlanSteps)
            {
                break;
            }

            if (item is not JsonObject itemObj)
            {
                continue;
            }

            var title = TryReadString(FindPropertyIgnoreCase(itemObj, TitlePropertyNames));
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var status = NormalizeStatus(TryReadString(FindPropertyIgnoreCase(itemObj, StatusPropertyNames)));
            result.Add(new PlanStepItem
            {
                Title = title.Trim(),
                Status = status
            });
        }

        return true;
    }

    public static bool TryParseAcpPlanUpdate(JsonElement paramsEl, out List<PlanStepItem> steps)
    {
        steps = [];
        if (paramsEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var updateEl = paramsEl.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object
            ? u
            : paramsEl;

        var type = ReadElementString(updateEl, "sessionUpdate");
        if (string.IsNullOrWhiteSpace(type))
        {
            type = ReadElementString(updateEl, "type");
        }

        if (!type.Equals("plan", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        JsonElement entriesEl = default;
        var hasEntries = (updateEl.TryGetProperty("entries", out entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
                         || (updateEl.TryGetProperty("steps", out entriesEl) && entriesEl.ValueKind == JsonValueKind.Array);

        if (!hasEntries)
        {
            // Jangan kosongkan kartu plan hanya karena event metadata ACP tidak membawa array entries/steps
            return false;
        }

        foreach (var entry in entriesEl.EnumerateArray())
        {
            if (steps.Count >= MaxPlanSteps)
            {
                break;
            }

            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var title = ReadElementString(entry, "content");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = ReadElementString(entry, "title");
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var status = NormalizeStatus(ReadElementString(entry, "status"));
            steps.Add(new PlanStepItem
            {
                Title = title.Trim(),
                Status = status
            });
        }

        return true;
    }

    private static bool HasPlanStepArrayShape(string? rawInput)
    {
        var root = ParseJsonNodeUnwrapped(rawInput);
        if (root is not JsonObject obj)
        {
            return false;
        }

        // Hanya periksa nama array task/plan spesifik ("steps", "entries", "todos", "tasks") agar tidak salah deteksi
        JsonArray? arr = null;
        foreach (var prop in obj)
        {
            if (prop.Value is JsonArray candidate &&
                (prop.Key.Equals("steps", StringComparison.OrdinalIgnoreCase) ||
                 prop.Key.Equals("entries", StringComparison.OrdinalIgnoreCase) ||
                 prop.Key.Equals("todos", StringComparison.OrdinalIgnoreCase) ||
                 prop.Key.Equals("tasks", StringComparison.OrdinalIgnoreCase)))
            {
                arr = candidate;
                break;
            }
        }

        if (arr is null || arr.Count == 0)
        {
            return false;
        }

        foreach (var item in arr)
        {
            if (item is not JsonObject itemObj)
            {
                continue;
            }

            var hasTitle = TryReadString(FindPropertyIgnoreCase(itemObj, ["title", "content", "task"])) is { Length: > 0 };
            var hasStatus = TryReadString(FindPropertyIgnoreCase(itemObj, StatusPropertyNames)) is { Length: > 0 };
            if (hasTitle && hasStatus)
            {
                return true;
            }
        }

        return false;
    }

    private static JsonNode? ParseJsonNodeUnwrapped(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(raw);
            // Tangani JSON string ganda (double-encoded) yang kadang dikirim MCP/ACP
            if (node is JsonValue val && val.TryGetValue<string>(out var inner) && !string.IsNullOrWhiteSpace(inner))
            {
                return JsonNode.Parse(inner);
            }

            return node;
        }
        catch
        {
            return null;
        }
    }

    private static JsonNode? FindPropertyIgnoreCase(JsonObject obj, ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            foreach (var prop in obj)
            {
                if (prop.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value is not null)
                {
                    return prop.Value;
                }
            }
        }

        return null;
    }

    private static string? TryReadString(JsonNode? node)
        => node is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;

    private static string ReadElementString(JsonElement obj, string prop)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }
}
