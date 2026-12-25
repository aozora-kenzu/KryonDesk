using System.Text;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

public sealed record PortableSkillItem(
    string Name,
    string Title,
    string Description,
    string Content,
    string FilePath,
    bool IsProjectLocal);

public sealed record LoadedProjectRules(
    string SourcePath,
    string Content);

public sealed record CompactionOutcome(
    bool Compacted,
    int OriginalMessageCount,
    int NewMessageCount,
    int EstimatedTokensBefore,
    int EstimatedTokensAfter,
    string SummaryText);

// Manajer portable untuk Project Rules (AGENTS.md / .kryonrules), Portable Skills (data/skills/),
// Persistent Project Memory (data/memory/), dan Context Compaction (/compact) lintas semua 7 provider
public static class ProjectContextService
{
    public const int MaxRulesChars = 8000;
    public const int MaxMemoryChars = 6000;
    public const int MaxSkillChars = 32_000;

    private static readonly string[] RuleFileNames = ["AGENTS.md", ".kryonrules", ".cursorrules"];

    public static LoadedProjectRules? LoadProjectRules(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return null;
        }

        // 1. Cari di root workspace terlebih dahulu
        foreach (var fileName in RuleFileNames)
        {
            var candidate = Path.Combine(workspaceRoot, fileName);
            if (File.Exists(candidate))
            {
                return ReadRuleFile(candidate);
            }
        }

        // 2. Fallback: cek AGENTS.md satu tingkat di atas (mendukung monorepo / global apps_build/AGENTS.md)
        var parent = Directory.GetParent(workspaceRoot)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent))
        {
            var parentAgents = Path.Combine(parent, "AGENTS.md");
            if (File.Exists(parentAgents))
            {
                return ReadRuleFile(parentAgents);
            }
        }

        return null;
    }

    private static LoadedProjectRules? ReadRuleFile(string path)
    {
        try
        {
            var raw = ReadTextBounded(path, MaxRulesChars, out var truncated).Trim();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (truncated)
            {
                raw += "\n...[truncated]";
            }
            return new LoadedProjectRules(path, raw);
        }
        catch
        {
            return null;
        }
    }

    // Membaca file teks dengan batas karakter menggunakan StreamReader + buffer char[] agar file besar tidak memenuhi RAM
    private static string ReadTextBounded(string path, int maxChars)
        => ReadTextBounded(path, maxChars, out _);

    private static string ReadTextBounded(string path, int maxChars, out bool truncated)
    {
        truncated = false;
        if (maxChars <= 0) return string.Empty;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var target = maxChars + 1;
        var sb = new StringBuilder(Math.Min(target, 4096));
        var buffer = new char[4096];

        while (sb.Length < target)
        {
            var toRead = Math.Min(buffer.Length, target - sb.Length);
            var read = reader.Read(buffer, 0, toRead);
            if (read <= 0) break;
            sb.Append(buffer, 0, read);
        }

        if (sb.Length > maxChars)
        {
            truncated = true;
            sb.Length = maxChars;
        }

        return sb.ToString();
    }

    // Membaca bagian akhir file memory secara terbatas agar entri terbaru tetap terbaca tanpa memuat seluruh file besar ke RAM
    private static string ReadTextTailBounded(string path, int maxChars)
    {
        if (maxChars <= 0) return string.Empty;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var maxBytes = (long)maxChars * 4L;
        var seeked = false;
        if (stream.Length > maxBytes)
        {
            seeked = true;
            stream.Seek(stream.Length - maxBytes, SeekOrigin.Begin);
            // Lewati byte lanjutan UTF-8 agar pembacaan dimulai di batas karakter yang valid
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                if ((b & 0xC0) != 0x80)
                {
                    stream.Seek(-1, SeekOrigin.Current);
                    break;
                }
            }
        }

        // Sisa stream dijamin <= maxBytes (maxChars * 4 byte), jadi baca sampai EOF agar karakter paling akhir tidak terpotong
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: !seeked);
        var sb = new StringBuilder(Math.Min(maxChars, 4096));
        var buffer = new char[4096];
        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            sb.Append(buffer, 0, read);
        }

        var raw = sb.ToString().Trim();
        return raw.Length > maxChars ? raw[^maxChars..] : raw;
    }

    public static List<PortableSkillItem> LoadSkills(string globalSkillsDir, string? workspaceRoot = null)
    {
        var byName = new Dictionary<string, PortableSkillItem>(StringComparer.OrdinalIgnoreCase);

        void LoadFromDir(string dir, bool isProjectLocal)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var raw = ReadTextBounded(file, MaxSkillChars).Trim();
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    var slug = SanitizeSlug(Path.GetFileNameWithoutExtension(file));
                    if (string.IsNullOrWhiteSpace(slug)) continue;

                    var (title, desc, body) = ParseSkillMarkdown(raw, slug);
                    byName[slug] = new PortableSkillItem(slug, title, desc, body, file, isProjectLocal);
                }
                catch { }
            }
        }

        // Global portable skills lebih dulu, lalu project-local skills bisa menimpa jika namanya sama
        LoadFromDir(globalSkillsDir, isProjectLocal: false);
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            LoadFromDir(Path.Combine(workspaceRoot, ".kryondesk", "skills"), isProjectLocal: true);
        }

        return byName.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static PortableSkillItem SaveGlobalSkill(string globalSkillsDir, string name, string description, string instructions)
    {
        Directory.CreateDirectory(globalSkillsDir);
        var slug = SanitizeSlug(name);
        if (string.IsNullOrWhiteSpace(slug))
        {
            throw new ArgumentException("Skill name must contain letters or digits.", nameof(name));
        }

        var filePath = Path.Combine(globalSkillsDir, $"{slug}.md");
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"title: {name.Trim()}");
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.AppendLine($"description: {description.Trim()}");
        }
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(instructions.Trim());

        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(false));
        return new PortableSkillItem(slug, name.Trim(), description.Trim(), instructions.Trim(), filePath, IsProjectLocal: false);
    }

    public static string ExpandSkillPrompt(PortableSkillItem skill, string? userArguments)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Active Skill: /{skill.Name} — {skill.Title}]");
        sb.AppendLine(skill.Content.Trim());
        if (!string.IsNullOrWhiteSpace(userArguments))
        {
            sb.AppendLine();
            sb.AppendLine("[User Request]");
            sb.Append(userArguments.Trim());
        }
        return sb.ToString();
    }

    public static string GetMemoryFilePath(string memoryDirectory, string? projectId, string? projectName)
    {
        Directory.CreateDirectory(memoryDirectory);
        var nameSlug = SanitizeSlug(projectName);
        var idSlug = SanitizeSlug(projectId);

        // Gunakan kunci unik {slug}-{projectId} saat projectId tersedia agar dua proyek bernama sama tidak saling menimpa
        string key;
        if (!string.IsNullOrWhiteSpace(nameSlug) && !string.IsNullOrWhiteSpace(idSlug))
        {
            key = $"{nameSlug}-{idSlug}";
        }
        else if (!string.IsNullOrWhiteSpace(idSlug))
        {
            key = idSlug;
        }
        else if (!string.IsNullOrWhiteSpace(nameSlug))
        {
            key = nameSlug;
        }
        else
        {
            key = "global";
        }

        return Path.Combine(memoryDirectory, $"{key}.md");
    }

    private static string? GetLegacyMemoryFilePath(string memoryDirectory, string? projectId, string? projectName)
    {
        var nameSlug = SanitizeSlug(projectName);
        var idSlug = SanitizeSlug(projectId);
        if (string.IsNullOrWhiteSpace(nameSlug) || string.IsNullOrWhiteSpace(idSlug))
        {
            return null;
        }

        return Path.Combine(memoryDirectory, $"{nameSlug}.md");
    }

    public static string LoadProjectMemory(string memoryDirectory, string? projectId, string? projectName)
    {
        var file = GetMemoryFilePath(memoryDirectory, projectId, projectName);
        if (!File.Exists(file))
        {
            var legacyFile = GetLegacyMemoryFilePath(memoryDirectory, projectId, projectName);
            if (legacyFile is null || !File.Exists(legacyFile))
            {
                return string.Empty;
            }
            file = legacyFile;
        }

        try
        {
            return ReadTextTailBounded(file, MaxMemoryChars);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string AppendProjectMemory(string memoryDirectory, string? projectId, string? projectName, string note)
    {
        var trimmed = (note ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;

        var file = GetMemoryFilePath(memoryDirectory, projectId, projectName);
        var headerNeeded = !File.Exists(file) || new FileInfo(file).Length == 0;
        var sb = new StringBuilder();
        if (headerNeeded)
        {
            var label = string.IsNullOrWhiteSpace(projectName) ? "Global" : projectName.Trim();
            sb.AppendLine($"# Project Memory — {label}");
            sb.AppendLine();
        }
        sb.AppendLine($"- [{DateTimeOffset.Now:yyyy-MM-dd HH:mm}] {trimmed}");
        File.AppendAllText(file, sb.ToString(), new UTF8Encoding(false));
        return file;
    }

    public static void ClearProjectMemory(string memoryDirectory, string? projectId, string? projectName)
    {
        var file = GetMemoryFilePath(memoryDirectory, projectId, projectName);
        if (File.Exists(file))
        {
            File.Delete(file);
        }

        var legacyFile = GetLegacyMemoryFilePath(memoryDirectory, projectId, projectName);
        if (legacyFile is not null && !string.Equals(legacyFile, file, StringComparison.OrdinalIgnoreCase) && File.Exists(legacyFile))
        {
            File.Delete(legacyFile);
        }
    }

    public static string BuildCombinedContextPrompt(
        string? workspaceRoot,
        string memoryDirectory,
        string? projectId,
        string? projectName)
    {
        var sb = new StringBuilder();

        var rules = LoadProjectRules(workspaceRoot);
        if (rules is not null)
        {
            sb.AppendLine($"[Project Rules ({Path.GetFileName(rules.SourcePath)})]");
            sb.AppendLine(rules.Content);
            sb.AppendLine();
        }

        var memory = LoadProjectMemory(memoryDirectory, projectId, projectName);
        if (!string.IsNullOrWhiteSpace(memory))
        {
            sb.AppendLine("[Persistent Project Memory]");
            sb.AppendLine(memory);
        }

        return sb.ToString().Trim();
    }

    // Context Compaction (/compact): merangkum pesan-pesan lama menjadi 1 blok ringkasan padat sambil mempertahankan urutan role valid (user/assistant bergantian)
    public static CompactionOutcome CompactConversation(List<ChatMessage> messages, int keepRecentCount = 6)
    {
        var originalCount = messages.Count;
        var estBefore = EstimateTokens(messages);
        var keep = Math.Max(1, keepRecentCount);

        if (originalCount <= keep + 1)
        {
            return new CompactionOutcome(
                Compacted: false,
                OriginalMessageCount: originalCount,
                NewMessageCount: originalCount,
                EstimatedTokensBefore: estBefore,
                EstimatedTokensAfter: estBefore,
                SummaryText: string.Empty);
        }

        var splitIndex = originalCount - keep;

        // Geser splitIndex agar recent dimulai dengan role "assistant" sehingga setelah pesan ringkasan (role "user")
        // urutan role tetap bergantian rapi tanpa dua pesan ber-role sama berturut-turut (mencegah HTTP 400 di Anthropic/Gemini)
        if (splitIndex < originalCount && string.Equals(messages[splitIndex].Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            if (splitIndex + 1 < originalCount &&
                string.Equals(messages[splitIndex + 1].Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                splitIndex++;
            }
            else if (splitIndex - 1 >= 2 &&
                     string.Equals(messages[splitIndex - 1].Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                splitIndex--;
            }
        }

        var older = messages.Take(splitIndex).ToList();
        var recent = messages.Skip(splitIndex).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"[Previous conversation summary — Compacted Context Summary: {older.Count} earlier message(s) condensed at {DateTimeOffset.Now:yyyy-MM-dd HH:mm}]");
        sb.AppendLine();

        var touchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var userHighlights = new List<string>();
        var assistantHighlights = new List<string>();

        foreach (var msg in older)
        {
            foreach (var diff in msg.FileDiffs)
            {
                if (!string.IsNullOrWhiteSpace(diff.RelativePath))
                {
                    touchedFiles.Add(diff.RelativePath);
                }
            }

            var snippet = CollapseSingleLine(msg.Content, 180);
            if (string.IsNullOrWhiteSpace(snippet)) continue;

            if (msg.Role == "user")
            {
                userHighlights.Add(snippet);
            }
            else if (msg.Role == "assistant")
            {
                assistantHighlights.Add(snippet);
            }
        }

        if (userHighlights.Count > 0)
        {
            sb.AppendLine("**Earlier User Requests:**");
            foreach (var u in userHighlights.TakeLast(8))
            {
                sb.AppendLine($"- {u}");
            }
            sb.AppendLine();
        }

        if (assistantHighlights.Count > 0)
        {
            sb.AppendLine("**Earlier Outcomes & Decisions:**");
            foreach (var a in assistantHighlights.TakeLast(6))
            {
                sb.AppendLine($"- {a}");
            }
            sb.AppendLine();
        }

        if (touchedFiles.Count > 0)
        {
            sb.AppendLine("**Files Modified Earlier:**");
            foreach (var f in touchedFiles.Take(20))
            {
                sb.AppendLine($"- `{f}`");
            }
        }

        var summaryText = sb.ToString().Trim();
        var summaryMessage = new ChatMessage
        {
            Role = "user",
            ModelDisplay = "Context Compaction",
            ProviderName = "KryonDesk",
            Timestamp = DateTimeOffset.UtcNow,
            Content = summaryText
        };

        // Pastikan hasil compaction selalu diawali role "user" dan menggabungkan pesan ber-role sama yang berurutan
        var compacted = new List<ChatMessage> { summaryMessage };
        foreach (var msg in recent)
        {
            if (msg.Role is not ("user" or "assistant"))
            {
                continue;
            }

            var prev = compacted[^1];
            if (string.Equals(prev.Role, msg.Role, StringComparison.OrdinalIgnoreCase))
            {
                compacted[^1] = MergeAdjacentSameRole(prev, msg);
            }
            else
            {
                compacted.Add(msg);
            }
        }

        messages.Clear();
        messages.AddRange(compacted);

        var estAfter = EstimateTokens(messages);
        return new CompactionOutcome(
            Compacted: true,
            OriginalMessageCount: originalCount,
            NewMessageCount: messages.Count,
            EstimatedTokensBefore: estBefore,
            EstimatedTokensAfter: estAfter,
            SummaryText: summaryText);
    }

    private static ChatMessage MergeAdjacentSameRole(ChatMessage first, ChatMessage second)
    {
        var mergedContent = string.IsNullOrWhiteSpace(first.Content)
            ? second.Content
            : (string.IsNullOrWhiteSpace(second.Content)
                ? first.Content
                : $"{first.Content.TrimEnd()}\n\n{second.Content.TrimStart()}");

        var mergedReasoning = string.IsNullOrWhiteSpace(first.ReasoningContent)
            ? second.ReasoningContent
            : (string.IsNullOrWhiteSpace(second.ReasoningContent)
                ? first.ReasoningContent
                : $"{first.ReasoningContent.TrimEnd()}\n\n{second.ReasoningContent.TrimStart()}");

        return new ChatMessage
        {
            Id = second.Id,
            Role = first.Role,
            Content = mergedContent,
            ReasoningContent = mergedReasoning,
            ModelDisplay = string.IsNullOrWhiteSpace(second.ModelDisplay) ? first.ModelDisplay : second.ModelDisplay,
            ProviderName = string.IsNullOrWhiteSpace(second.ProviderName) ? first.ProviderName : second.ProviderName,
            Timestamp = second.Timestamp,
            DurationSeconds = first.DurationSeconds + second.DurationSeconds,
            IsError = first.IsError || second.IsError,
            Attachments = [.. first.Attachments, .. second.Attachments],
            Steps = [.. first.Steps, .. second.Steps],
            FileDiffs = [.. first.FileDiffs, .. second.FileDiffs],
            Usage = second.Usage ?? first.Usage
        };
    }

    public static int EstimateTokens(IEnumerable<ChatMessage> messages)
    {
        var totalChars = 0;
        foreach (var m in messages)
        {
            totalChars += m.Content?.Length ?? 0;
            totalChars += m.ReasoningContent?.Length ?? 0;
        }
        return Math.Max(0, (int)Math.Ceiling(totalChars / 4.0));
    }

    private static (string Title, string Description, string Body) ParseSkillMarkdown(string raw, string fallbackSlug)
    {
        var title = fallbackSlug;
        var description = "Portable KryonDesk skill";
        var body = raw;

        if (raw.StartsWith("---", StringComparison.Ordinal))
        {
            var endIdx = raw.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (endIdx > 3)
            {
                var frontmatter = raw[3..endIdx];
                body = raw[(endIdx + 4)..].Trim();
                foreach (var line in frontmatter.Split('\n'))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
                    {
                        title = trimmed[6..].Trim().Trim('"', '\'');
                    }
                    else if (trimmed.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                    {
                        description = trimmed[12..].Trim().Trim('"', '\'');
                    }
                }
            }
        }
        else
        {
            var firstLine = raw.Split('\n', 2)[0].Trim();
            if (firstLine.StartsWith("# ", StringComparison.Ordinal))
            {
                title = firstLine[2..].Trim();
            }
        }

        return (string.IsNullOrWhiteSpace(title) ? fallbackSlug : title, description, body);
    }

    private static string CollapseSingleLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var single = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return single.Length <= maxLen ? single : single[..maxLen] + "...";
    }

    public static string SanitizeSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder();
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is '-' or '_' or ' ') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
