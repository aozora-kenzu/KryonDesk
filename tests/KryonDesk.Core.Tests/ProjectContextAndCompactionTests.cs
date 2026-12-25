using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ProjectContextAndCompactionTests : IDisposable
{
    private readonly string _tempDir;

    public ProjectContextAndCompactionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-ctx-{Guid.NewGuid():N}");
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

    [Fact]
    public void LoadProjectRules_ReadsWorkspaceAgentsOrFallsBackToParentAgents()
    {
        var parentAgents = Path.Combine(_tempDir, "AGENTS.md");
        File.WriteAllText(parentAgents, "# Global Portable Rules\nNever write to registry.");

        var childWorkspace = Path.Combine(_tempDir, "MyApp");
        Directory.CreateDirectory(childWorkspace);

        // Fallback ke parent AGENTS.md jika workspace belum punya
        var fromParent = ProjectContextService.LoadProjectRules(childWorkspace);
        Assert.NotNull(fromParent);
        Assert.Equal(parentAgents, fromParent!.SourcePath);
        Assert.Contains("Never write to registry.", fromParent.Content);

        // Workspace .kryonrules menang atas parent AGENTS.md
        var localRules = Path.Combine(childWorkspace, ".kryonrules");
        File.WriteAllText(localRules, "Always use Avalonia 12.");
        var fromChild = ProjectContextService.LoadProjectRules(childWorkspace);
        Assert.NotNull(fromChild);
        Assert.Equal(localRules, fromChild!.SourcePath);
        Assert.Contains("Always use Avalonia 12.", fromChild.Content);
    }

    [Fact]
    public void LoadSkills_MergesGlobalAndProjectLocal_AndExpandsPrompt()
    {
        var globalSkills = Path.Combine(_tempDir, "global-skills");
        var workspace = Path.Combine(_tempDir, "proj");
        var localSkills = Path.Combine(workspace, ".kryondesk", "skills");
        Directory.CreateDirectory(localSkills);

        ProjectContextService.SaveGlobalSkill(globalSkills, "audit-bug", "Audit code for bugs", "Inspect all changed files and list real bugs.");
        File.WriteAllText(Path.Combine(localSkills, "release-check.md"), "# Release Checklist\nVerify CHANGELOG and build.bat.");

        var skills = ProjectContextService.LoadSkills(globalSkills, workspace);
        Assert.Equal(2, skills.Count);

        var audit = skills.Single(s => s.Name == "audit-bug");
        Assert.False(audit.IsProjectLocal);
        Assert.Equal("Audit code for bugs", audit.Description);

        var release = skills.Single(s => s.Name == "release-check");
        Assert.True(release.IsProjectLocal);
        Assert.Equal("Release Checklist", release.Title);

        var expanded = ProjectContextService.ExpandSkillPrompt(audit, "focus on ChatView.axaml.cs");
        Assert.Contains("[Active Skill: /audit-bug", expanded);
        Assert.Contains("Inspect all changed files", expanded);
        Assert.Contains("focus on ChatView.axaml.cs", expanded);
    }

    [Fact]
    public void PersistentProjectMemory_AppendsLoadsAndClearsCleanly()
    {
        var memoryDir = Path.Combine(_tempDir, "memory");
        Assert.Equal(string.Empty, ProjectContextService.LoadProjectMemory(memoryDir, "p1", "KryonDesk"));

        var file = ProjectContextService.AppendProjectMemory(memoryDir, "p1", "KryonDesk", "Skip Parallel Agents for portable build.");
        Assert.True(File.Exists(file));

        var loaded = ProjectContextService.LoadProjectMemory(memoryDir, "p1", "KryonDesk");
        Assert.Contains("# Project Memory — KryonDesk", loaded);
        Assert.Contains("Skip Parallel Agents for portable build.", loaded);

        var combined = ProjectContextService.BuildCombinedContextPrompt(_tempDir, memoryDir, "p1", "KryonDesk");
        Assert.Contains("[Persistent Project Memory]", combined);

        ProjectContextService.ClearProjectMemory(memoryDir, "p1", "KryonDesk");
        Assert.Equal(string.Empty, ProjectContextService.LoadProjectMemory(memoryDir, "p1", "KryonDesk"));
    }

    [Fact]
    public void CompactConversation_CondensesOlderTurnsAndKeepsRecentIntact()
    {
        var messages = new List<ChatMessage>();
        for (var i = 1; i <= 10; i++)
        {
            messages.Add(new ChatMessage
            {
                Role = i % 2 == 1 ? "user" : "assistant",
                Content = $"Turn {i}: " + new string('x', 400),
                FileDiffs = i == 2 ? [new FileDiffRecord { RelativePath = "src/App.cs", AddedLines = 10, RemovedLines = 2 }] : []
            });
        }

        var outcome = ProjectContextService.CompactConversation(messages, keepRecentCount: 4);

        Assert.True(outcome.Compacted);
        Assert.Equal(10, outcome.OriginalMessageCount);
        Assert.Equal(4, outcome.NewMessageCount); // summary (user) digabung dengan Turn 7 (user) agar role tetap bergantian (BUG-T18)
        Assert.True(outcome.EstimatedTokensAfter < outcome.EstimatedTokensBefore);
        Assert.Equal("user", messages[0].Role);
        Assert.Contains("Compacted Context Summary", messages[0].Content);
        Assert.Contains("src/App.cs", messages[0].Content);
        Assert.Contains("Turn 7:", messages[0].Content);
        Assert.StartsWith("Turn 10:", messages[^1].Content);
        for (var i = 1; i < messages.Count; i++)
        {
            Assert.NotEqual(messages[i - 1].Role, messages[i].Role);
        }
    }
}
