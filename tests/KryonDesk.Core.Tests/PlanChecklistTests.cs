using System.Text.Json;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class PlanChecklistTests
{
    [Fact]
    public void PlanChecklistHelper_ParseFromToolArguments_NormalizesAliasesAndCapsAtMax()
    {
        const string json = """
            {
              "steps": [
                { "title": "Inspect parser", "status": "completed" },
                { "title": "Implement UI", "status": "in-progress" },
                { "title": "Add tests", "status": "pending" },
                { "title": "Legacy step", "status": "cancelled" },
                { "title": "Broken step", "status": "error" },
                { "title": "   ", "status": "pending" }
              ]
            }
            """;

        var parsed = PlanChecklistHelper.ParseFromToolArguments(json);
        Assert.Equal(5, parsed.Count);
        Assert.Equal(PlanStepStatus.Done, parsed[0].Status);
        Assert.Equal(PlanStepStatus.InProgress, parsed[1].Status);
        Assert.Equal(PlanStepStatus.Pending, parsed[2].Status);
        Assert.Equal(PlanStepStatus.Skipped, parsed[3].Status);
        Assert.Equal(PlanStepStatus.Failed, parsed[4].Status);

        Assert.Empty(PlanChecklistHelper.ParseFromToolArguments("{ bad json"));
        Assert.Empty(PlanChecklistHelper.ParseFromToolArguments(null));

        var many = string.Join(",", Enumerable.Range(1, 30).Select(i => $"{{\"title\":\"Step {i}\",\"status\":\"pending\"}}"));
        var capped = PlanChecklistHelper.ParseFromToolArguments($"{{\"steps\":[{many}]}}");
        Assert.Equal(PlanChecklistHelper.MaxPlanSteps, capped.Count);
    }

    [Fact]
    public void PlanChecklistHelper_TryParseAcpPlanUpdate_ParsesPlanAndIgnoresOtherUpdates()
    {
        using var planDoc = JsonDocument.Parse("""
            {
              "update": {
                "sessionUpdate": "plan",
                "entries": [
                  { "content": "Create helper", "status": "completed" },
                  { "content": "Wire UI card", "status": "in_progress" },
                  { "content": "Run tests", "status": "pending" }
                ]
              }
            }
            """);

        Assert.True(PlanChecklistHelper.TryParseAcpPlanUpdate(planDoc.RootElement, out var steps));
        Assert.Equal(3, steps.Count);
        Assert.Equal("Create helper", steps[0].Title);
        Assert.Equal(PlanStepStatus.Done, steps[0].Status);
        Assert.Equal(PlanStepStatus.InProgress, steps[1].Status);
        Assert.Equal(PlanStepStatus.Pending, steps[2].Status);

        using var otherDoc = JsonDocument.Parse("""
            {
              "update": {
                "sessionUpdate": "agent_message_chunk",
                "content": { "type": "text", "text": "hello" }
              }
            }
            """);
        Assert.False(PlanChecklistHelper.TryParseAcpPlanUpdate(otherDoc.RootElement, out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void PermissionPolicy_And_WorkspaceTools_ExposeUpdatePlanAsReadOnly()
    {
        Assert.Equal(ToolRiskLevel.ReadOnly, PermissionPolicy.Classify("update_plan"));
        Assert.False(PermissionPolicy.RequiresApproval(PermissionMode.RequestReview, ToolRiskLevel.ReadOnly));
        Assert.False(PermissionPolicy.RequiresApproval(PermissionMode.Auto, ToolRiskLevel.ReadOnly));
        Assert.False(PermissionPolicy.RequiresApproval(PermissionMode.Turbo, ToolRiskLevel.ReadOnly));

        var specs = WorkspaceTools.GetToolSpecs();
        Assert.Contains(specs, s => s.Name == "update_plan");
    }

    [Fact]
    public void ChatMessage_PlanSteps_RoundTripsAndIsBackwardCompatible()
    {
        var original = new ChatMessage
        {
            Role = "assistant",
            Content = "Working",
            PlanSteps =
            [
                new PlanStepItem { Title = "Step 1", Status = PlanStepStatus.Done },
                new PlanStepItem { Title = "Step 2", Status = PlanStepStatus.InProgress }
            ]
        };

        var json = JsonSerializer.Serialize(original, JsonFileStore.DefaultOptions);
        var loaded = JsonSerializer.Deserialize<ChatMessage>(json, JsonFileStore.DefaultOptions)!;
        Assert.Equal(2, loaded.PlanSteps.Count);
        Assert.Equal("Step 1", loaded.PlanSteps[0].Title);
        Assert.Equal(PlanStepStatus.Done, loaded.PlanSteps[0].Status);
        Assert.Equal(PlanStepStatus.InProgress, loaded.PlanSteps[1].Status);

        var legacy = JsonSerializer.Deserialize<ChatMessage>("""{"role":"assistant","content":"Old"}""", JsonFileStore.DefaultOptions)!;
        Assert.NotNull(legacy.PlanSteps);
        Assert.Empty(legacy.PlanSteps);
    }
}
