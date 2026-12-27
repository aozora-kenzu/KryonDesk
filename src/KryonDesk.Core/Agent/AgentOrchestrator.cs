using System.Diagnostics;
using System.Text;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.Agent;

public enum ToolApprovalDecision
{
    Approve,
    ApproveSession,
    Deny
}

public sealed class ToolApprovalRequest
{
    public string ToolName { get; set; } = string.Empty;
    public string ArgumentsPreview { get; set; } = string.Empty;
    public ToolRiskLevel RiskLevel { get; set; }
}

public sealed class AgentRunContext
{
    public required ProviderConfig Provider { get; set; }
    public required string ModelId { get; set; }
    public ModelDescriptor? ModelDescriptor { get; set; }
    public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Standard;
    public WorkspaceMode WorkspaceMode { get; set; } = WorkspaceMode.Agent;
    public required List<ChatMessage> History { get; set; }
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string DataDirectory { get; set; } = string.Empty;
    public HostMode HostMode { get; set; } = HostMode.Local;
    public SshHostConfig? SshHost { get; set; }
    public PermissionMode PermissionMode { get; set; } = PermissionMode.RequestReview;
    public List<McpPluginConfig> EnabledPlugins { get; set; } = [];
    public List<ConnectorConfig> EnabledConnectors { get; set; } = [];
    public string SystemPromptOverride { get; set; } = string.Empty;
    public string ProjectContextPrompt { get; set; } = string.Empty;
    public int MaxSteps { get; set; } = 15;
    public string? AccountId { get; set; }
    public bool RequestInlineSessionTitle { get; set; }
    public HashSet<string> SessionApprovedTools { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Action<string>? OnTextDelta { get; set; }
    public Action<string>? OnReasoningDelta { get; set; }
    public Action<string>? OnSessionTitleDetected { get; set; }
    public Action<AgentStepItem>? OnStepUpdated { get; set; }
    public Action<List<PlanStepItem>>? OnPlanUpdated { get; set; }
    public Action<FileDiffRecord>? OnDiffRecorded { get; set; }
    public Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? OnApprovalRequested { get; set; }
}

// Orkestrator loop agent multi-step: streaming teks, reasoning, built-in tools, MCP tools, dan diff review
public sealed class AgentOrchestrator
{
    private readonly ProviderRouter _router;
    private readonly WorkspaceTools _workspaceTools;
    private readonly McpClientService _mcpClient;
    private readonly AppLogService _log;
    private readonly CopilotAcpClient? _copilotAcp;
    private readonly AgyAcpClient? _agyAcp;
    private readonly ConnectorManagerService? _connectorManager;

    public AgentOrchestrator(
        ProviderRouter router,
        WorkspaceTools workspaceTools,
        McpClientService mcpClient,
        AppLogService log,
        CopilotAcpClient? copilotAcp = null,
        AgyAcpClient? agyAcp = null,
        ConnectorManagerService? connectorManager = null)
    {
        _router = router;
        _workspaceTools = workspaceTools;
        _mcpClient = mcpClient;
        _log = log;
        _copilotAcp = copilotAcp;
        _agyAcp = agyAcp;
        _connectorManager = connectorManager;
    }

    public async Task<ChatMessage> RunTurnAsync(AgentRunContext ctx, CancellationToken cancellationToken = default)
    {
        if (ctx.Provider.Kind == ProviderKind.AntigravityCli && _agyAcp is not null)
        {
            // Selalu gunakan 1 akun Antigravity CLI yang dipilih manual oleh user (tanpa auto-rotasi)
            var activeAgy = _router.ResolveActiveAgyAccount(ctx.AccountId);
            if (activeAgy is null)
            {
                var noAccMsg = "> **Antigravity CLI Account Required:** No Antigravity CLI account is configured yet.\n\nOpen **Settings -> Accounts -> Antigravity CLI**, add an account profile, and sign in with Google.";
                ctx.OnTextDelta?.Invoke(noAccMsg);
                return new ChatMessage
                {
                    Role = "assistant",
                    ModelDisplay = ctx.ModelDescriptor?.DisplayName ?? ctx.ModelId,
                    ProviderName = ctx.Provider.Name,
                    Timestamp = DateTimeOffset.UtcNow,
                    Content = noAccMsg,
                    IsError = true
                };
            }

            return await _agyAcp.RunTurnAsync(ctx, activeAgy.Id, _router.LoadSettings(), cancellationToken);
        }

        if (ctx.Provider.Kind == ProviderKind.GitHubModels && _copilotAcp is not null)
        {
            // Selalu gunakan PAT dari 1 akun GitHub Copilot yang dipilih manual (tanpa auto-rotasi)
            var pat = _router.ResolveApiKey(ctx.Provider, ctx.AccountId);
            return await _copilotAcp.RunTurnAsync(ctx, pat, cancellationToken);
        }

        var sw = Stopwatch.StartNew();
        var assistantMsg = new ChatMessage
        {
            Role = "assistant",
            ModelDisplay = ctx.ModelDescriptor?.DisplayName ?? ctx.ModelId,
            ProviderName = ctx.Provider.Name,
            Timestamp = DateTimeOffset.UtcNow
        };

        var mcpToolMap = new Dictionary<string, (McpPluginConfig Plugin, McpToolDefinition Tool)>(StringComparer.OrdinalIgnoreCase);
        var connectorToolMap = new Dictionary<string, ExposedConnectorTool>(StringComparer.OrdinalIgnoreCase);
        var specs = new List<AiToolSpec>();
        var usedToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var isChatOnly = ctx.WorkspaceMode == WorkspaceMode.ChatOnly;
        var hasWorkspace = !isChatOnly && !string.IsNullOrWhiteSpace(ctx.WorkspaceRoot) &&
                           (ctx.HostMode == HostMode.Ssh || Directory.Exists(ctx.WorkspaceRoot));
        if (hasWorkspace)
        {
            foreach (var spec in WorkspaceTools.GetToolSpecs())
            {
                usedToolNames.Add(spec.Name);
                specs.Add(spec);
            }
        }

        if (!isChatOnly)
        {
            foreach (var plugin in ctx.EnabledPlugins.Where(p => p.Enabled))
            {
                foreach (var tool in plugin.DiscoveredTools)
                {
                    var perm = ConnectorPolicyEvaluator.GetEffectivePermission(plugin, tool);
                    if (!ConnectorPolicyEvaluator.ShouldExposeTool(perm))
                    {
                        continue;
                    }

                    // Deduplikasi nama tool agar tidak mengirim dua AiToolSpec bernama identik (HTTP 400)
                    var safeName = AllocateUniqueToolName($"mcp__{Sanitize(plugin.Name)}__{Sanitize(tool.Name)}", usedToolNames);
                    mcpToolMap[safeName] = (plugin, tool);
                    specs.Add(new AiToolSpec
                    {
                        Name = safeName,
                        Description = $"[MCP: {plugin.Name}] {tool.Description}",
                        InputSchemaJson = string.IsNullOrWhiteSpace(tool.InputSchemaJson)
                            ? "{\"type\":\"object\",\"properties\":{}}"
                            : tool.InputSchemaJson
                    });
                }
            }

            if (_connectorManager is not null && ctx.EnabledConnectors.Count > 0)
            {
                foreach (var connTool in _connectorManager.GetExposedTools(ctx.EnabledConnectors))
                {
                    var safeName = AllocateUniqueToolName(connTool.FullToolName, usedToolNames);
                    connectorToolMap[safeName] = connTool;
                    specs.Add(new AiToolSpec
                    {
                        Name = safeName,
                        Description = $"[{connTool.Config.Name}] {connTool.Action.Title}: {connTool.Action.Description}",
                        InputSchemaJson = string.IsNullOrWhiteSpace(connTool.Action.InputSchemaJson)
                            ? "{\"type\":\"object\",\"properties\":{}}"
                            : connTool.Action.InputSchemaJson
                    });
                }
            }
        }

        var aiMessages = ConvertHistory(ctx.History, ctx.DataDirectory);
        var systemPrompt = BuildSystemPrompt(ctx, hasWorkspace, mcpToolMap.Count, connectorToolMap.Count);
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var totalUsage = new TokenUsage();
        var maxSteps = Math.Clamp(ctx.MaxSteps, 1, 30);
        var hitMaxSteps = false;

        WorkspaceDiffTracker.WorkspaceSnapshot? diffSnapshot = null;
        if (!isChatOnly && hasWorkspace && ctx.HostMode == HostMode.Local)
        {
            try { diffSnapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(ctx.WorkspaceRoot, cancellationToken); }
            catch { }
        }

        try
        {
            for (var step = 0; step < maxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var resolvedEffort = ctx.ModelDescriptor is not null
                ? ModelEffortDetector.ResolveEffort(ctx.ModelDescriptor, ctx.ThinkingEffort)
                : ctx.ThinkingEffort;

            var req = new AiChatRequest
            {
                ModelId = ctx.ModelId,
                SystemPrompt = systemPrompt,
                Messages = aiMessages,
                Tools = ctx.ModelDescriptor?.SupportsTools == false ? [] : specs,
                ThinkingEffort = resolvedEffort
            };

            var roundText = new StringBuilder();
            var toolCalls = new List<AiToolCall>();
            string? streamError = null;
            var addedRoundSeparator = false;

            await foreach (var evt in _router.StreamChatAsync(ctx.Provider, req, cancellationToken))
            {
                switch (evt.Kind)
                {
                    case AiStreamEventKind.TextDelta:
                        if (!addedRoundSeparator && contentBuilder.Length > 0 && contentBuilder[^1] != '\n')
                        {
                            contentBuilder.Append("\n\n");
                            ctx.OnTextDelta?.Invoke("\n\n");
                        }
                        addedRoundSeparator = true;
                        roundText.Append(evt.Text);
                        contentBuilder.Append(evt.Text);
                        ctx.OnTextDelta?.Invoke(evt.Text);
                        break;

                    case AiStreamEventKind.ReasoningDelta:
                        reasoningBuilder.Append(evt.Text);
                        ctx.OnReasoningDelta?.Invoke(evt.Text);
                        break;

                    case AiStreamEventKind.ToolCallCompleted when evt.ToolCall is not null:
                        toolCalls.Add(evt.ToolCall);
                        break;

                    case AiStreamEventKind.Usage when evt.Usage is not null:
                        totalUsage.InputTokens += evt.Usage.InputTokens;
                        totalUsage.OutputTokens += evt.Usage.OutputTokens;
                        totalUsage.ReasoningTokens += evt.Usage.ReasoningTokens;
                        break;

                    case AiStreamEventKind.Error:
                        streamError = evt.Text;
                        break;
                }
            }

            if (streamError is not null)
            {
                _log.Error("Agent", $"Stream error from {ctx.Provider.Name}: {streamError}");
                assistantMsg.IsError = true;
                var errNote = $"\n\n> **Provider Error:** {streamError}";
                contentBuilder.Append(errNote);
                ctx.OnTextDelta?.Invoke(errNote);
                break;
            }

            if (toolCalls.Count == 0)
            {
                break;
            }

            aiMessages.Add(new AiMessage
            {
                Role = "assistant",
                Content = roundText.ToString(),
                ToolCalls = toolCalls
            });

            foreach (var tc in toolCalls)
            {
                // update_plan / update_steps / todo_write hanya memperbarui kartu checklist live di UI tanpa menambah noise pada timeline file
                if (tc.Name.Equals("update_plan", StringComparison.OrdinalIgnoreCase) ||
                    tc.Name.Equals("update_steps", StringComparison.OrdinalIgnoreCase) ||
                    tc.Name.Equals("todo_write", StringComparison.OrdinalIgnoreCase))
                {
                    var planSteps = PlanChecklistHelper.ParseFromToolArguments(tc.ArgumentsJson);
                    assistantMsg.PlanSteps = planSteps;
                    ctx.OnPlanUpdated?.Invoke([.. planSteps]);

                    aiMessages.Add(new AiMessage
                    {
                        Role = "tool",
                        ToolResult = new AiToolResult
                        {
                            ToolCallId = tc.Id,
                            ToolName = tc.Name,
                            Content = $"Plan checklist updated ({planSteps.Count} step(s)).",
                            IsError = false
                        }
                    });
                    continue;
                }

                var isConnectorCall = connectorToolMap.TryGetValue(tc.Name, out var connTool);
                (McpPluginConfig Plugin, McpToolDefinition Tool) mcpEntry = default;
                var isMcpCall = !isConnectorCall && mcpToolMap.TryGetValue(tc.Name, out mcpEntry);
                var initKind = isConnectorCall || isMcpCall ? AgentStepKind.Mcp : InferStepKind(tc.Name);
                var initPath = AgentActivityFormatter.ExtractPathFromInput(tc.ArgumentsJson);
                var (initDetails, initRange) = AgentActivityFormatter.FormatToolDetails(tc.ArgumentsJson, null, initKind, initPath);
                var stepItem = new AgentStepItem
                {
                    Kind = initKind,
                    TargetPath = initPath,
                    Summary = isConnectorCall && connTool is not null
                        ? $"Connector {connTool.Config.Name}: {connTool.Action.Title}"
                        : AgentActivityFormatter.CleanStepSummary(FormatInitialToolSummary(tc.Name), initKind, tc.ArgumentsJson, initPath),
                    LineRange = initRange,
                    Details = initDetails,
                    Status = AgentStepStatus.Running
                };
                assistantMsg.Steps.Add(stepItem);
                ctx.OnStepUpdated?.Invoke(stepItem);

                var toolSw = Stopwatch.StartNew();
                string toolOutput;
                bool isErr;

                try
                {
                    if (isConnectorCall && connTool is not null && _connectorManager is not null)
                    {
                        // Kebijakan Connector independen dari mode Composer (Ask tetap meminta konfirmasi walau Composer di mode Turbo)
                        var exec = await _connectorManager.ExecuteExposedToolAsync(
                            connTool,
                            tc.ArgumentsJson,
                            async (req, ct) =>
                            {
                                if (ctx.OnApprovalRequested is null) return false;
                                var preview = req.ArgumentsJson.Length > 500 ? req.ArgumentsJson[..500] + "..." : req.ArgumentsJson;
                                var approval = await ctx.OnApprovalRequested(new ToolApprovalRequest
                                {
                                    ToolName = $"Connector {req.ConnectorName}: {req.ActionTitle} ({req.ActionName})",
                                    ArgumentsPreview = preview,
                                    RiskLevel = ToolRiskLevel.ShellSensitive
                                }, ct);
                                return approval != ToolApprovalDecision.Deny;
                            },
                            cancellationToken);

                        isErr = exec.IsError;
                        toolOutput = exec.Output;
                        stepItem.Summary = $"Connector {connTool.Config.Name}: {connTool.Action.Title}";
                        stepItem.Details = toolOutput;
                        stepItem.Status = isErr
                            ? (toolOutput.StartsWith("User denied", StringComparison.OrdinalIgnoreCase) ? AgentStepStatus.Denied : AgentStepStatus.Failed)
                            : AgentStepStatus.Completed;
                    }
                    else if (isMcpCall && mcpEntry.Plugin is not null && mcpEntry.Tool is not null)
                    {
                        // Kebijakan Custom MCP Plugin juga independen dari mode Composer
                        var mcpPerm = ConnectorPolicyEvaluator.GetEffectivePermission(mcpEntry.Plugin, mcpEntry.Tool);
                        if (!ConnectorPolicyEvaluator.ShouldExposeTool(mcpPerm))
                        {
                            isErr = true;
                            toolOutput = $"MCP tool '{mcpEntry.Tool.Name}' is turned Off.";
                            stepItem.Summary = $"Disabled {mcpEntry.Plugin.Name}: {mcpEntry.Tool.Name}";
                            stepItem.Status = AgentStepStatus.Denied;
                            stepItem.Details = toolOutput;
                        }
                        else
                        {
                            var mcpDecision = ToolApprovalDecision.Approve;
                            if (ConnectorPolicyEvaluator.RequiresUserApproval(mcpPerm))
                            {
                                mcpDecision = ctx.OnApprovalRequested is null
                                    ? ToolApprovalDecision.Deny
                                    : await ctx.OnApprovalRequested(new ToolApprovalRequest
                                    {
                                        ToolName = $"MCP {mcpEntry.Plugin.Name}: {mcpEntry.Tool.Name}",
                                        ArgumentsPreview = tc.ArgumentsJson.Length > 500 ? tc.ArgumentsJson[..500] + "..." : tc.ArgumentsJson,
                                        RiskLevel = ToolRiskLevel.ShellSensitive
                                    }, cancellationToken);
                            }

                            if (mcpDecision == ToolApprovalDecision.Deny)
                            {
                                isErr = true;
                                toolOutput = "User denied permission to run this MCP tool.";
                                stepItem.Summary = $"Denied {mcpEntry.Plugin.Name}: {mcpEntry.Tool.Name}";
                                stepItem.Status = AgentStepStatus.Denied;
                                stepItem.Details = toolOutput;
                            }
                            else
                            {
                                var mcpRes = await _mcpClient.CallToolAsync(mcpEntry.Plugin, mcpEntry.Tool.Name, tc.ArgumentsJson, cancellationToken);
                                isErr = mcpRes.IsError;
                                toolOutput = mcpRes.Output;
                                stepItem.Summary = $"MCP {mcpEntry.Plugin.Name}: {mcpEntry.Tool.Name}";
                                stepItem.Details = toolOutput;
                                stepItem.Status = isErr ? AgentStepStatus.Failed : AgentStepStatus.Completed;
                            }
                        }
                    }
                    else
                    {
                        var risk = PermissionPolicy.Classify(tc.Name, tc.ArgumentsJson);
                        var canUseSessionApproval = PermissionPolicy.CanUseSessionApproval(risk);
                        bool alreadySessionApproved;
                        lock (ctx.SessionApprovedTools)
                        {
                            alreadySessionApproved = canUseSessionApproval && ctx.SessionApprovedTools.Contains(tc.Name);
                        }
                        var needsApproval = PermissionPolicy.RequiresApproval(ctx.PermissionMode, risk)
                                            && !alreadySessionApproved;

                        var decision = ToolApprovalDecision.Approve;
                        if (needsApproval && ctx.OnApprovalRequested is null)
                        {
                            // Fail closed: tanpa callback approval, tool yang butuh review ditolak.
                            decision = ToolApprovalDecision.Deny;
                        }
                        else if (needsApproval)
                        {
                            decision = await ctx.OnApprovalRequested!(new ToolApprovalRequest
                            {
                                ToolName = tc.Name,
                                ArgumentsPreview = tc.ArgumentsJson.Length > 500 ? tc.ArgumentsJson[..500] + "..." : tc.ArgumentsJson,
                                RiskLevel = risk
                            }, cancellationToken);

                            if (decision == ToolApprovalDecision.ApproveSession && canUseSessionApproval)
                            {
                                lock (ctx.SessionApprovedTools)
                                {
                                    ctx.SessionApprovedTools.Add(tc.Name);
                                }
                            }
                        }

                        if (decision == ToolApprovalDecision.Deny)
                        {
                            isErr = true;
                            toolOutput = "User denied permission to run this tool.";
                            stepItem.Summary = $"Denied {tc.Name}";
                            stepItem.Status = AgentStepStatus.Denied;
                            stepItem.Details = toolOutput;
                        }
                        else
                        {
                            var outcome = await _workspaceTools.ExecuteAsync(
                                tc.Name, tc.ArgumentsJson, ctx.WorkspaceRoot, ctx.HostMode, ctx.SshHost, cancellationToken);
                            isErr = outcome.IsError;
                            toolOutput = outcome.Output;
                            var resolvedPath = !string.IsNullOrWhiteSpace(outcome.TargetPath)
                                ? AgentActivityFormatter.NormalizePathString(outcome.TargetPath)
                                : initPath;
                            var (formattedDetails, formattedRange) = AgentActivityFormatter.FormatToolDetails(tc.ArgumentsJson, toolOutput, outcome.StepKind, resolvedPath);
                            stepItem.Kind = outcome.StepKind;
                            stepItem.TargetPath = resolvedPath;
                            stepItem.Summary = AgentActivityFormatter.CleanStepSummary(outcome.Summary, outcome.StepKind, tc.ArgumentsJson, resolvedPath);
                            stepItem.LineRange = string.IsNullOrWhiteSpace(outcome.LineRange) ? formattedRange : outcome.LineRange;
                            stepItem.Details = string.IsNullOrWhiteSpace(formattedDetails) ? outcome.Output : formattedDetails;
                            stepItem.Status = isErr ? AgentStepStatus.Failed : AgentStepStatus.Completed;

                            if (outcome.Diff is not null)
                            {
                                stepItem.AddedLines = outcome.Diff.AddedLines;
                                stepItem.RemovedLines = outcome.Diff.RemovedLines;
                                var mergedDiff = WorkspaceDiffTracker.UpsertDiff(assistantMsg.FileDiffs, outcome.Diff);
                                ctx.OnDiffRecorded?.Invoke(mergedDiff);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    stepItem.Status = AgentStepStatus.Failed;
                    stepItem.DurationMs = toolSw.ElapsedMilliseconds;
                    ctx.OnStepUpdated?.Invoke(stepItem);
                    throw;
                }
                catch (Exception ex)
                {
                    // Tangani exception tak terduga dari tool agar step tidak macet Running dan LLM tetap menerima error terstruktur
                    _log.Error("Agent", $"Tool '{tc.Name}' failed with unhandled exception: {ex.Message}");
                    isErr = true;
                    toolOutput = $"Error executing tool '{tc.Name}': {ex.Message}";
                    stepItem.Summary = $"Failed {tc.Name}";
                    stepItem.Details = toolOutput;
                    stepItem.Status = AgentStepStatus.Failed;
                }

                stepItem.DurationMs = toolSw.ElapsedMilliseconds;
                ctx.OnStepUpdated?.Invoke(stepItem);

                aiMessages.Add(new AiMessage
                {
                    Role = "tool",
                    ToolResult = new AiToolResult
                    {
                        ToolCallId = tc.Id,
                        ToolName = tc.Name,
                        Content = toolOutput,
                        IsError = isErr
                    }
                });
            }

            if (step == maxSteps - 1)
            {
                hitMaxSteps = true;
            }
        }

            if (hitMaxSteps)
            {
                var limitNote = $"\n\n> **Step Limit Reached:** Stopped after executing {maxSteps} agent step(s). Send a follow-up message to continue.";
                contentBuilder.Append(limitNote);
                ctx.OnTextDelta?.Invoke(limitNote);
            }
        }
        finally
        {
            if (diffSnapshot is not null)
            {
                try
                {
                    var detected = await WorkspaceDiffTracker.ComputeDiffsAsync(diffSnapshot, CancellationToken.None);
                    foreach (var diff in detected)
                    {
                        // Tetap jalankan UpsertDiff agar perubahan lanjutan oleh run_command tidak meninggalkan diff lama
                        var existing = assistantMsg.FileDiffs.FirstOrDefault(d => d.RelativePath.Equals(diff.RelativePath, StringComparison.OrdinalIgnoreCase));
                        var previousUnified = existing?.UnifiedDiff;
                        var merged = WorkspaceDiffTracker.UpsertDiff(assistantMsg.FileDiffs, diff);
                        if (existing is null || !string.Equals(previousUnified, merged.UnifiedDiff, StringComparison.Ordinal))
                        {
                            ctx.OnDiffRecorded?.Invoke(merged);
                        }
                    }
                }
                catch { }
            }
        }

        sw.Stop();
        assistantMsg.Content = contentBuilder.ToString().Trim();
        assistantMsg.ReasoningContent = reasoningBuilder.ToString().Trim();
        assistantMsg.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);

        if (totalUsage.TotalTokens > 0)
        {
            _router.RecordUsage(ctx.Provider, ctx.ModelDescriptor, ctx.ModelId, totalUsage, ctx.ProjectId, ctx.ProjectName);
            assistantMsg.Usage = totalUsage;
        }

        return assistantMsg;
    }

    private static List<AiMessage> ConvertHistory(List<ChatMessage> history, string dataDirectory)
    {
        var list = new List<AiMessage>();
        foreach (var msg in history)
        {
            if (msg.Role is not ("user" or "assistant")) continue;
            var content = msg.Content;
            var images = new List<AiImageContent>();

            if (msg.Role == "user" && msg.Attachments.Count > 0)
            {
                var nonImages = msg.Attachments.Where(a => a.Kind != AttachmentKind.Image).ToList();
                var imageAtts = msg.Attachments.Where(a => a.Kind == AttachmentKind.Image).ToList();
                var missingImages = new List<string>();

                foreach (var imgAtt in imageAtts)
                {
                    var loaded = ImageAttachmentHelper.TryLoadImageContent(imgAtt, dataDirectory);
                    if (loaded is not null)
                    {
                        images.Add(loaded);
                    }
                    else
                    {
                        missingImages.Add(imgAtt.Label);
                    }
                }

                if (nonImages.Count > 0 || missingImages.Count > 0)
                {
                    var sb = new StringBuilder(content);
                    sb.AppendLine();
                    sb.AppendLine("\n[Attached Context]");
                    foreach (var att in nonImages)
                    {
                        sb.AppendLine($"- {att.Kind}: {att.Label} ({att.Path})");
                        if (!string.IsNullOrWhiteSpace(att.ContentPreview))
                        {
                            sb.AppendLine("```");
                            sb.AppendLine(att.ContentPreview);
                            sb.AppendLine("```");
                        }
                    }
                    foreach (var miss in missingImages)
                    {
                        sb.AppendLine($"- [Image unavailable: {miss}]");
                    }
                    content = sb.ToString().Trim();
                }
            }

            list.Add(new AiMessage { Role = msg.Role, Content = content, Images = images });
        }
        return list;
    }

    private static string BuildSystemPrompt(AgentRunContext ctx, bool hasWorkspace, int mcpToolCount, int connectorToolCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are KryonDesk, a concise, accurate, and capable AI engineering assistant running inside a portable Windows desktop workspace.");
        sb.AppendLine($"Current date/time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz}.");

        if (ctx.WorkspaceMode == WorkspaceMode.ChatOnly)
        {
            sb.AppendLine("Mode: Chat-only. Answer conversationally without invoking tools, editing files, or running commands.");
        }
        else if (hasWorkspace)
        {
            var mode = ctx.HostMode == HostMode.Ssh && ctx.SshHost is not null
                ? $"SSH host '{ctx.SshHost.Name}' ({ctx.SshHost.Username}@{ctx.SshHost.Host}:{ctx.SshHost.Port})"
                : "Local Windows machine";
            sb.AppendLine($"Execution target: {mode}.");
            sb.AppendLine($"Workspace path: {ctx.WorkspaceRoot}");
            sb.AppendLine("When inspecting or modifying files, use the provided workspace tools carefully and report exact file paths and changes.");
            sb.AppendLine("For multi-step tasks (3+ distinct steps), call update_plan to show a live checklist (mark the active step in_progress and completed steps done).");
        }

        if (connectorToolCount > 0)
        {
            var names = string.Join(", ", ctx.EnabledConnectors
                .Where(c => c.IsInstalled && c.Enabled && c.IsConnected)
                .Select(c => c.Handle));
            sb.AppendLine($"You also have {connectorToolCount} connected universal Connector tool(s) ({names}). Respect user approval prompts for sensitive actions.");
        }

        if (mcpToolCount > 0)
        {
            sb.AppendLine($"You also have {mcpToolCount} connected MCP plugin tool(s) available.");
        }

        if (!string.IsNullOrWhiteSpace(ctx.ProjectContextPrompt))
        {
            sb.AppendLine();
            sb.AppendLine(ctx.ProjectContextPrompt.Trim());
        }

        if (!string.IsNullOrWhiteSpace(ctx.SystemPromptOverride))
        {
            sb.AppendLine();
            sb.AppendLine(ctx.SystemPromptOverride.Trim());
        }

        return sb.ToString().Trim();
    }

    private static AgentStepKind InferStepKind(string toolName) => toolName.ToLowerInvariant() switch
    {
        "read_file" => AgentStepKind.Read,
        "write_file" or "edit_file" => AgentStepKind.Edit,
        "list_directory" or "search_files" => AgentStepKind.Search,
        "run_command" => AgentStepKind.Command,
        "git_status" or "git_diff" => AgentStepKind.Git,
        _ => AgentStepKind.Mcp
    };

    private static string FormatInitialToolSummary(string toolName) => toolName.ToLowerInvariant() switch
    {
        "read_file" => "Viewing file...",
        "write_file" or "edit_file" => "Editing file...",
        "list_directory" => "Finding files...",
        "search_files" => "Searching files...",
        "git_status" or "git_diff" => "Checking Git status...",
        "run_command" => "Running command...",
        _ => $"Calling {toolName}..."
    };

    private static string AllocateUniqueToolName(string baseName, HashSet<string> usedNames)
    {
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        var suffix = 2;
        while (true)
        {
            var candidate = $"{baseName}_{suffix}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
            suffix++;
        }
    }

    private static string Sanitize(string raw)
        => new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}
