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
            var raw = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (raw.Length > MaxRulesChars)
            {
                raw = raw[..MaxRulesChars] + "\n...[truncated]";
            }
            return new LoadedProjectRules(path, raw);
        }
        catch
        {
            return null;
        }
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
                    var raw = File.ReadAllText(file, Encoding.UTF8).Trim();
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
        var key = !string.IsNullOrWhiteSpace(projectName)
            ? SanitizeSlug(projectName)
            : (!string.IsNullOrWhiteSpace(projectId) ? SanitizeSlug(projectId) : "global");
        if (string.IsNullOrWhiteSpace(key)) key = "global";
        return Path.Combine(memoryDirectory, $"{key}.md");
    }

    public static string LoadProjectMemory(string memoryDirectory, string? projectId, string? projectName)
    {
        var file = GetMemoryFilePath(memoryDirectory, projectId, projectName);
        if (!File.Exists(file)) return string.Empty;
        try
        {
            var raw = File.ReadAllText(file, Encoding.UTF8).Trim();
            if (raw.Length > MaxMemoryChars)
            {
                raw = raw[^MaxMemoryChars..];
            }
            return raw;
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

    // Context Compaction (/compact): merangkum pesan-pesan lama menjadi 1 blok ringkasan padat sambil mempertahankan pesan terbaru utuh
    public static CompactionOutcome CompactConversation(List<ChatMessage> messages, int keepRecentCount = 6)
    {
        var originalCount = messages.Count;
        var estBefore = EstimateTokens(messages);

        if (originalCount <= keepRecentCount + 1)
        {
            return new CompactionOutcome(
                Compacted: false,
                OriginalMessageCount: originalCount,
                NewMessageCount: originalCount,
                EstimatedTokensBefore: estBefore,
                EstimatedTokensAfter: estBefore,
                SummaryText: string.Empty);
        }

        var splitIndex = originalCount - keepRecentCount;
        var older = messages.Take(splitIndex).ToList();
        var recent = messages.Skip(splitIndex).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"[Compacted Context Summary — {older.Count} earlier message(s) condensed at {DateTimeOffset.Now:yyyy-MM-dd HH:mm}]");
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
            Role = "assistant",
            ModelDisplay = "Context Compaction",
            ProviderName = "KryonDesk",
            Timestamp = DateTimeOffset.UtcNow,
            Content = summaryText
        };

        messages.Clear();
        messages.Add(summaryMessage);
        messages.AddRange(recent);

        var estAfter = EstimateTokens(messages);
        return new CompactionOutcome(
            Compacted: true,
            OriginalMessageCount: originalCount,
            NewMessageCount: messages.Count,
            EstimatedTokensBefore: estBefore,
            EstimatedTokensAfter: estAfter,
            SummaryText: summaryText);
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
