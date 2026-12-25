using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Parser dan normalisasi untuk live plan checklist (baik dari ACP sessionUpdate "plan" maupun tool BYOK "update_plan")
public static class PlanChecklistHelper
{
    public const int MaxPlanSteps = 20;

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

    public static List<PlanStepItem> ParseFromToolArguments(string? argumentsJson)
    {
        var result = new List<PlanStepItem>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return result;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(argumentsJson);
        }
        catch
        {
            return result;
        }

        JsonArray? arr = null;
        if (root is JsonObject obj)
        {
            arr = obj["steps"] as JsonArray ?? obj["entries"] as JsonArray;
        }
        else if (root is JsonArray directArr)
        {
            arr = directArr;
        }

        if (arr is null)
        {
            return result;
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

            var title = TryReadString(itemObj["title"]) ?? TryReadString(itemObj["content"]);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var status = NormalizeStatus(TryReadString(itemObj["status"]));
            result.Add(new PlanStepItem
            {
                Title = title.Trim(),
                Status = status
            });
        }

        return result;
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
            return true;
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
