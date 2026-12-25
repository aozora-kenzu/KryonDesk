using System.Text;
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
        "parentId",
        "parent_id",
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
        "subagentToolCallId",
        "subagent_tool_call_id",
        "agentId",
        "agent_id",
        "agentName",
        "agent_name",
        "sourceAgent",
        "source_agent",
        "delegatedBy",
        "delegated_by",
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
        "subagent",
        "agent",
        "source"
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
        if (obj.ValueKind != JsonValueKind.Object || depth > 4)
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
                         name.Equals("tool_call_id", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("toolUseId", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("tool_use_id", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }

                    if ((name.Equals("role", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("agentRole", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("agent_role", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("source", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("origin", StringComparison.OrdinalIgnoreCase)) &&
                        (str.Contains("subagent", StringComparison.OrdinalIgnoreCase) ||
                         str.Equals("explore", StringComparison.OrdinalIgnoreCase) ||
                         str.Equals("child", StringComparison.OrdinalIgnoreCase)))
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

// Filter streaming stateful untuk menyaring blok XML internal sub-agent ACP (mis. <final_answer>...</final_answer> dari explore sub-agent Copilot CLI)
// agar tidak pernah bocor ke tampilan chat utama, sambil tetap mempertahankan contoh tag di dalam fenced code block (``` / ~~~).
public sealed class AcpSubagentOutputFilter
{
    private static readonly string[] SuppressedTags =
    [
        "final_answer",
        "subagent_result",
        "subagent_output",
        "explore_result"
    ];

    private const int MaxOpeningTagLength = 64;

    private readonly StringBuilder _pending = new();
    private string? _activeSuppressedTag;
    private bool _inCodeFence;
    private char _fenceChar;
    private bool _atLineStart = true;
    private bool _hasEmittedAnyText;
    private bool _trimLeadingNewlines;

    public string ProcessDelta(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return string.Empty;
        }

        _pending.Append(delta);
        var output = new StringBuilder();

        while (_pending.Length > 0)
        {
            if (_activeSuppressedTag is not null)
            {
                var closeEnd = TryFindClosingTagEnd(_pending, _activeSuppressedTag);
                if (closeEnd >= 0)
                {
                    _pending.Remove(0, closeEnd);
                    _activeSuppressedTag = null;
                    _trimLeadingNewlines = !_hasEmittedAnyText;
                    continue;
                }

                // Simpan hanya ekor seukuran panjang maksimal tag penutup agar memori tetap kecil saat membuang blok bocor panjang
                var keepTail = _activeSuppressedTag.Length + 8;
                if (_pending.Length > keepTail)
                {
                    _pending.Remove(0, _pending.Length - keepTail);
                }
                break;
            }

            if (_trimLeadingNewlines)
            {
                var removeCount = 0;
                while (removeCount < _pending.Length && _pending[removeCount] is '\r' or '\n')
                {
                    removeCount++;
                }
                if (removeCount > 0)
                {
                    _pending.Remove(0, removeCount);
                }
                if (_pending.Length == 0)
                {
                    break;
                }
                _trimLeadingNewlines = false;
            }

            var text = _pending.ToString();
            var idx = 0;
            var emittedUntil = 0;
            var needMoreData = false;
            var switchedToSuppressed = false;

            while (idx < text.Length)
            {
                // Deteksi batas fenced code block (``` atau ~~~ di awal baris)
                if (_atLineStart && (text[idx] == '`' || text[idx] == '~'))
                {
                    var ch = text[idx];
                    var runLen = 1;
                    while (idx + runLen < text.Length && text[idx + runLen] == ch)
                    {
                        runLen++;
                    }

                    // Jika masih 1-2 karakter di ujung buffer, tunggu chunk berikutnya sebelum memutuskan apakah ini fence
                    if (idx + runLen == text.Length && runLen < 3)
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, idx);
                        needMoreData = true;
                        break;
                    }

                    if (runLen >= 3)
                    {
                        if (!_inCodeFence)
                        {
                            _inCodeFence = true;
                            _fenceChar = ch;
                        }
                        else if (_fenceChar == ch)
                        {
                            _inCodeFence = false;
                            _fenceChar = '\0';
                        }
                    }

                    _atLineStart = false;
                    idx += runLen;
                    continue;
                }

                if (!_inCodeFence && text[idx] == '<')
                {
                    var match = InspectTagAt(text, idx);
                    if (match.Kind == TagMatchKind.IncompletePrefix)
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, idx);
                        needMoreData = true;
                        break;
                    }

                    if (match.Kind == TagMatchKind.OpeningSuppressed)
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, match.EndIndex);
                        _activeSuppressedTag = match.TagName;
                        switchedToSuppressed = true;
                        break;
                    }

                    if (match.Kind is TagMatchKind.StrayClosingSuppressed or TagMatchKind.SelfClosingSuppressed)
                    {
                        EmitRange(text, emittedUntil, idx, output);
                        _pending.Remove(0, match.EndIndex);
                        _trimLeadingNewlines = !_hasEmittedAnyText;
                        switchedToSuppressed = true;
                        break;
                    }
                }

                var current = text[idx];
                if (current == '\n')
                {
                    _atLineStart = true;
                }
                else if (current != '\r' && current != ' ' && current != '\t')
                {
                    _atLineStart = false;
                }
                else if (!_atLineStart)
                {
                    _atLineStart = false;
                }

                idx++;
            }

            if (needMoreData)
            {
                break;
            }

            if (switchedToSuppressed)
            {
                continue;
            }

            EmitRange(text, emittedUntil, text.Length, output);
            _pending.Clear();
            break;
        }

        return output.ToString();
    }

    public string Flush()
    {
        if (_activeSuppressedTag is not null)
        {
            _pending.Clear();
            _activeSuppressedTag = null;
            return string.Empty;
        }

        if (_pending.Length == 0)
        {
            return string.Empty;
        }

        var remaining = _pending.ToString();
        _pending.Clear();
        if (!string.IsNullOrEmpty(remaining))
        {
            _hasEmittedAnyText = true;
        }
        return remaining;
    }

    private void EmitRange(string text, int start, int end, StringBuilder output)
    {
        if (end <= start) return;
        output.Append(text, start, end - start);
        _hasEmittedAnyText = true;
    }

    private enum TagMatchKind
    {
        NotSuppressed,
        IncompletePrefix,
        OpeningSuppressed,
        StrayClosingSuppressed,
        SelfClosingSuppressed
    }

    private readonly record struct TagMatchResult(TagMatchKind Kind, string TagName, int EndIndex);

    private static TagMatchResult InspectTagAt(string text, int startIdx)
    {
        var remLen = text.Length - startIdx;
        if (remLen <= 1)
        {
            return new TagMatchResult(TagMatchKind.IncompletePrefix, string.Empty, startIdx);
        }

        var isClosing = text[startIdx + 1] == '/';
        var nameStart = startIdx + (isClosing ? 2 : 1);
        if (nameStart >= text.Length)
        {
            return new TagMatchResult(TagMatchKind.IncompletePrefix, string.Empty, startIdx);
        }

        var nameEnd = nameStart;
        while (nameEnd < text.Length && (char.IsAsciiLetterOrDigit(text[nameEnd]) || text[nameEnd] == '_'))
        {
            nameEnd++;
        }

        var nameSpan = text.AsSpan(nameStart, nameEnd - nameStart);
        if (nameEnd == text.Length)
        {
            // Nama tag belum selesai; periksa apakah masih cocok sebagai awalan salah satu suppressed tag
            foreach (var tag in SuppressedTags)
            {
                if (tag.AsSpan().StartsWith(nameSpan, StringComparison.OrdinalIgnoreCase))
                {
                    return new TagMatchResult(TagMatchKind.IncompletePrefix, string.Empty, startIdx);
                }
            }
            return new TagMatchResult(TagMatchKind.NotSuppressed, string.Empty, startIdx);
        }

        string? matchedTag = null;
        foreach (var tag in SuppressedTags)
        {
            if (nameSpan.Equals(tag.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                matchedTag = tag;
                break;
            }
        }

        if (matchedTag is null)
        {
            return new TagMatchResult(TagMatchKind.NotSuppressed, string.Empty, startIdx);
        }

        // Setelah nama tag, hanya izinkan '>', '/', atau spasi/atribut sebelum '>' (hindari false positive seperti <final_answer_foo>)
        var afterChar = text[nameEnd];
        if (afterChar != '>' && !char.IsWhiteSpace(afterChar) && (isClosing || afterChar != '/'))
        {
            return new TagMatchResult(TagMatchKind.NotSuppressed, string.Empty, startIdx);
        }

        var searchLimit = Math.Min(text.Length, startIdx + MaxOpeningTagLength);
        var closeBracket = text.IndexOf('>', nameEnd, searchLimit - nameEnd);
        if (closeBracket < 0)
        {
            return (text.Length - startIdx) < MaxOpeningTagLength
                ? new TagMatchResult(TagMatchKind.IncompletePrefix, string.Empty, startIdx)
                : new TagMatchResult(TagMatchKind.NotSuppressed, string.Empty, startIdx);
        }

        if (!isClosing)
        {
            // Deteksi tag self-closing seperti <final_answer/> atau <final_answer /> agar tidak menelan sisa stream
            var prevIdx = closeBracket - 1;
            while (prevIdx >= nameEnd && char.IsWhiteSpace(text[prevIdx]))
            {
                prevIdx--;
            }

            if (prevIdx >= nameEnd && text[prevIdx] == '/')
            {
                return new TagMatchResult(TagMatchKind.SelfClosingSuppressed, matchedTag, closeBracket + 1);
            }

            if (afterChar == '/')
            {
                return new TagMatchResult(TagMatchKind.NotSuppressed, string.Empty, startIdx);
            }
        }

        return new TagMatchResult(
            isClosing ? TagMatchKind.StrayClosingSuppressed : TagMatchKind.OpeningSuppressed,
            matchedTag,
            closeBracket + 1);
    }

    private static int TryFindClosingTagEnd(StringBuilder buffer, string tagName)
    {
        var text = buffer.ToString();
        var needle = "</" + tagName;
        var pos = 0;

        while (pos < text.Length)
        {
            var found = text.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return -1;
            }

            var afterName = found + needle.Length;
            while (afterName < text.Length && char.IsWhiteSpace(text[afterName]))
            {
                afterName++;
            }

            if (afterName < text.Length && text[afterName] == '>')
            {
                return afterName + 1;
            }

            pos = found + 2;
        }

        return -1;
    }
}
