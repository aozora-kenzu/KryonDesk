using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Agy;

// Exception khusus bila `agy acp` mengembalikan error kode -32000 (Authentication required)
public sealed class AgyAuthenticationRequiredException : InvalidOperationException
{
    public AgyAuthenticationRequiredException(string message) : base(message) { }
}

// Client ACP (Agent Client Protocol) JSON-RPC 2.0 NDJSON untuk Google Antigravity CLI (`agy acp`)
// Mendukung multi-akun terisolasi per profil tanpa auto-rotasi otomatis saat kuota habis
public sealed class AgyAcpClient
{
    public const string AutoModelId = "auto";
    public const string AutoModelDisplayName = "Auto";

    private const int AcpProtocolVersion = 1;

    public static bool IsAutoModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        var normalized = modelId.Trim();
        return normalized.Equals(AutoModelId, StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("default", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("antigravity-cli", StringComparison.OrdinalIgnoreCase);
    }

    public static ModelDescriptor CreateAutoModel(ProviderConfig provider)
    {
        var model = new ModelDescriptor
        {
            Id = AutoModelId,
            DisplayName = AutoModelDisplayName,
            ProviderId = provider.Id,
            ProviderName = provider.Name,
            ProviderKind = ProviderKind.AntigravityCli,
            ContextWindow = 1_000_000,
            SupportsTools = true,
            Badge = "Auto"
        };
        ModelEffortDetector.Apply(model);
        return model;
    }

    public static List<ModelDescriptor> GetDefaultAgyModels(ProviderConfig provider)
        => [CreateAutoModel(provider)];

    private readonly PortablePaths _paths;
    private readonly AgyCliBinaryService _binaryService;
    private readonly SecretRedactor _redactor;
    private readonly AppLogService _log;

    [Obsolete("Use DiscoverModelsWithTierAsync to avoid concurrent mutable state races on singleton AgyAcpClient.")]
    public string LastDetectedTierName => string.Empty;

    public AgyAcpClient(
        PortablePaths paths,
        AgyCliBinaryService binaryService,
        SecretRedactor redactor,
        AppLogService log)
    {
        _paths = paths;
        _binaryService = binaryService;
        _redactor = redactor;
        _log = log;
    }

    public async Task<List<ModelDescriptor>> DiscoverModelsAsync(
        ProviderConfig provider,
        string? accountId = null,
        AppSettings? settings = null,
        string? workspaceDir = null,
        CancellationToken ct = default,
        bool allowCliFallback = true)
    {
        var (models, _) = await DiscoverModelsWithTierAsync(provider, accountId, settings, workspaceDir, ct, allowCliFallback);
        return models;
    }

    public async Task<(List<ModelDescriptor> Models, string TierName)> DiscoverModelsWithTierAsync(
        ProviderConfig provider,
        string? accountId = null,
        AppSettings? settings = null,
        string? workspaceDir = null,
        CancellationToken ct = default,
        bool allowCliFallback = true)
    {
        var detectedTierName = string.Empty;
        var binary = await _binaryService.DetectAsync(settings?.AgyExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            throw new InvalidOperationException(binary.DiagnosticMessage);
        }

        var cwd = !string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir)
            ? workspaceDir
            : _paths.AppDirectory;

        var models = new List<ModelDescriptor> { CreateAutoModel(provider) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AutoModelId };

        try
        {
            await using var session = await StartSessionProcessAsync(
                binary.ExecutablePath,
                cwd,
                [],
                accountId,
                settings,
                dangerouslySkipPermissions: false,
                ct);

            if (!string.IsNullOrWhiteSpace(session.TierName))
            {
                detectedTierName = session.TierName;
            }

            foreach (var entry in session.AvailableModels)
            {
                if (IsAutoModel(entry.Id)) continue;
                var trimmed = entry.Id.Trim();
                if (!seen.Add(trimmed)) continue;

                var m = new ModelDescriptor
                {
                    Id = trimmed,
                    DisplayName = NormalizeModelDisplayName(trimmed, entry.DisplayName),
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ProviderKind = ProviderKind.AntigravityCli,
                    ContextWindow = 1_000_000,
                    SupportsTools = true,
                    Badge = "agy"
                };

                if (session.PerModelEfforts.TryGetValue(trimmed, out var specificEfforts) && specificEfforts.Count > 0)
                {
                    m.SupportedParameters = ["thought_level"];
                    m.SupportedEfforts = specificEfforts;
                    m.SupportsReasoning = specificEfforts.Any(e => e != ThinkingEffort.Standard);
                    m.EffortDetectionNote = $"Supported levels from agy acp: {string.Join(", ", specificEfforts.Select(ModelEffortDetector.GetDisplayLabel))}.";
                }
                else if (session.PerModelEfforts.Count > 0)
                {
                    m.SupportsReasoning = false;
                    m.SupportedEfforts = [ThinkingEffort.Standard];
                    m.EffortDetectionNote = "Single built-in reasoning mode (agy CLI does not expose thought_level for this model).";
                }
                else if (session.ThoughtLevelOptions.Count > 0 && !trimmed.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
                {
                    m.SupportedParameters = ["thought_level"];
                    m.SupportedEfforts = MapThoughtLevelOptions(session.ThoughtLevelOptions);
                    m.SupportsReasoning = m.SupportedEfforts.Any(e => e != ThinkingEffort.Standard);
                    m.EffortDetectionNote = $"Detected via agy acp thought_level ({string.Join(", ", session.ThoughtLevelOptions)}).";
                }
                else
                {
                    ModelEffortDetector.Apply(m);
                }

                models.Add(m);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AgyAuthenticationRequiredException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!allowCliFallback) throw;
            _log.Warn("AgyACP", $"ACP model discovery fallback to `agy models`: {ex.Message}");
        }

        // Lengkapi atau fallback dengan `agy models` bila ACP tidak mengembalikan daftar model eksplisit
        if (allowCliFallback && models.Count == 1)
        {
            _log.Warn("AgyACP", "ACP session/new returned 0 explicit models; falling back to `agy models`.");
            var (ok, _, cliModels) = await _binaryService.TryListModelEntriesCliAsync(accountId, settings?.AgyExecutablePath, ct);
            if (ok)
            {
                var grouped = CollapseFlatModelVariants(cliModels);
                foreach (var entry in grouped.BaseModels)
                {
                    if (IsAutoModel(entry.Id) || !seen.Add(entry.Id)) continue;
                    var m = new ModelDescriptor
                    {
                        Id = entry.Id,
                        DisplayName = NormalizeModelDisplayName(entry.Id, entry.DisplayName),
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ProviderKind = ProviderKind.AntigravityCli,
                        ContextWindow = 1_000_000,
                        SupportsTools = true,
                        Badge = "agy"
                    };
                    if (grouped.EffortsByBaseId.TryGetValue(entry.Id, out var effs) && effs.Count > 0)
                    {
                        m.SupportedParameters = ["thought_level"];
                        m.SupportedEfforts = effs;
                        m.SupportsReasoning = effs.Any(e => e != ThinkingEffort.Standard);
                        m.EffortDetectionNote = $"Supported levels: {string.Join(", ", effs.Select(ModelEffortDetector.GetDisplayLabel))}.";
                    }
                    else
                    {
                        ModelEffortDetector.Apply(m);
                    }
                    models.Add(m);
                }
            }
        }

        if (models.Count == 1)
        {
            _log.Warn("AgyACP", "No explicit models returned by agy acp; keeping Auto (Antigravity CLI) model.");
        }

        return (models, detectedTierName);
    }

    public async Task<ChatMessage> RunTurnAsync(
        AgentRunContext ctx,
        string? accountId = null,
        AppSettings? settings = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var assistantMsg = new ChatMessage
        {
            Role = "assistant",
            ModelDisplay = ctx.ModelDescriptor?.DisplayName ?? ctx.ModelId,
            ProviderName = ctx.Provider.Name,
            Timestamp = DateTimeOffset.UtcNow
        };

        if (ctx.HostMode == HostMode.Ssh && ctx.SshHost is not null)
        {
            var sshMsg = $"> **Local Execution Only:** Antigravity CLI (`agy acp`) runs locally and does not support remote SSH host execution (`{ctx.SshHost.Name}`). Switch the host selector to **Local** before sending.";
            assistantMsg.IsError = true;
            assistantMsg.Content = sshMsg;
            ctx.OnTextDelta?.Invoke(sshMsg);
            return assistantMsg;
        }

        var binary = await _binaryService.DetectAsync(settings?.AgyExecutablePath, ct);
        if (!binary.IsInstalled)
        {
            var msg = binary.DiagnosticMessage;
            assistantMsg.IsError = true;
            assistantMsg.Content = $"> **Antigravity CLI Required:** {msg}";
            ctx.OnTextDelta?.Invoke(assistantMsg.Content);
            return assistantMsg;
        }

        var cwd = !string.IsNullOrWhiteSpace(ctx.WorkspaceRoot) && Directory.Exists(ctx.WorkspaceRoot)
            ? ctx.WorkspaceRoot
            : _paths.AppDirectory;

        var resolvedEffort = ctx.ModelDescriptor is not null
            ? ModelEffortDetector.ResolveEffort(ctx.ModelDescriptor, ctx.ThinkingEffort)
            : ctx.ThinkingEffort;

        var isChatOnly = ctx.WorkspaceMode == WorkspaceMode.ChatOnly;
        await using var connectorApprovalPipe = AcpConnectorBridgeHelper.CreateTurnApprovalPipe(ctx);
        JsonObject? bridgeEntry = null;
        if (!isChatOnly && connectorApprovalPipe is not null)
        {
            bridgeEntry = AcpConnectorBridgeHelper.BuildBridgeMcpServerEntry(
                connectorApprovalPipe.PipeName,
                approvalAuthToken: connectorApprovalPipe.AuthToken);
        }
        var mcpPayload = isChatOnly ? new JsonArray() : BuildMcpServersPayload(ctx.EnabledPlugins, bridgeEntry, _log);
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var stepMap = new Dictionary<string, AgentStepItem>(StringComparer.OrdinalIgnoreCase);
        var stepRawMap = new Dictionary<string, (string RawInput, string RawOutput)>(StringComparer.OrdinalIgnoreCase);
        var planToolCallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AcpProcessSession session;
        try
        {
            session = await StartSessionProcessAsync(
                binary.ExecutablePath,
                cwd,
                mcpPayload,
                accountId,
                settings,
                dangerouslySkipPermissions: !isChatOnly && ctx.PermissionMode == PermissionMode.Turbo,
                ct);
        }
        catch (AgyAuthenticationRequiredException authEx)
        {
            var msg = $"> **Authentication Required:** {authEx.Message}\n\nOpen **Settings -> Accounts -> Antigravity CLI** and sign in with your Google account.";
            assistantMsg.IsError = true;
            assistantMsg.Content = msg;
            ctx.OnTextDelta?.Invoke(msg);
            return assistantMsg;
        }

        await using (session)
        {
            await ConfigureSessionAsync(session, ctx.ModelId, resolvedEffort, ctx.PermissionMode, isChatOnly, ct);

            var hadToolSinceLastText = false;
            var subagentFilter = new AcpSubagentOutputFilter();
            // Selalu aktifkan filter <session_title> di semua turn ACP agar tag tidak pernah bocor meski muncul ulang di turn lanjutan
            var titleFilter = new SessionTitleTagFilter(
                ctx.RequestInlineSessionTitle ? (title => ctx.OnSessionTitleDetected?.Invoke(title)) : null);

            void EmitCleanDelta(string cleanText)
            {
                if (string.IsNullOrEmpty(cleanText)) return;
                if (hadToolSinceLastText && contentBuilder.Length > 0 && !contentBuilder.ToString().EndsWith('\n'))
                {
                    contentBuilder.Append("\n\n");
                }
                hadToolSinceLastText = false;
                contentBuilder.Append(cleanText);
                ctx.OnTextDelta?.Invoke(cleanText);
            }

            session.OnTextDelta = delta =>
            {
                var clean = subagentFilter.ProcessDelta(delta);
                clean = titleFilter.ProcessDelta(clean);
                EmitCleanDelta(clean);
            };
            session.OnReasoningDelta = delta =>
            {
                reasoningBuilder.Append(delta);
                ctx.OnReasoningDelta?.Invoke(delta);
            };
            session.OnPlanUpdated = planSteps =>
            {
                var redactedSteps = planSteps
                    .Select(p => new PlanStepItem
                    {
                        Title = _redactor.Redact(p.Title),
                        Status = p.Status
                    })
                    .ToList();
                assistantMsg.PlanSteps = redactedSteps;
                ctx.OnPlanUpdated?.Invoke([.. redactedSteps]);
            };
            session.OnToolCallUpdate = (id, title, kind, status, rawInput, rawOutput, locationPath, locationLine) =>
            {
                if (!hadToolSinceLastText)
                {
                    EmitCleanDelta(titleFilter.FlushSegment());
                }
                hadToolSinceLastText = true;
                stepRawMap.TryGetValue(id, out var prevRaw);
                var mergedInput = !string.IsNullOrWhiteSpace(rawInput) ? rawInput : prevRaw.RawInput;
                var mergedOutput = !string.IsNullOrWhiteSpace(rawOutput) ? rawOutput : prevRaw.RawOutput;
                stepRawMap[id] = (mergedInput, mergedOutput);

                // Alihkan tool call plan/task steps (mis. "Updated task steps") langsung ke Plan Card Antigravity tanpa noise di timeline
                var hasPlan = PlanChecklistHelper.TryExtractPlanFromToolCall(title, kind, mergedInput, mergedOutput, out var parsedPlan, out var isPlanTool);
                if (planToolCallIds.Contains(id) || isPlanTool)
                {
                    planToolCallIds.Add(id);
                    if (stepMap.Remove(id, out var staleStep))
                    {
                        assistantMsg.Steps.Remove(staleStep);
                    }
                    if (hasPlan)
                    {
                        var redactedPlan = parsedPlan
                            .Select(p => new PlanStepItem
                            {
                                Title = _redactor.Redact(p.Title),
                                Status = p.Status
                            })
                            .ToList();
                        assistantMsg.PlanSteps = redactedPlan;
                        ctx.OnPlanUpdated?.Invoke([.. redactedPlan]);
                    }
                    return;
                }

                var stepKind = MapToolKind(kind, title);
                var targetPath = AgentActivityFormatter.ExtractPathFromInput(mergedInput);
                if (string.IsNullOrWhiteSpace(targetPath) && !string.IsNullOrWhiteSpace(locationPath))
                {
                    targetPath = AgentActivityFormatter.NormalizePathString(locationPath);
                }
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    targetPath = AgentActivityFormatter.ExtractPathFromTitle(title);
                }

                var cleanSummary = AgentActivityFormatter.CleanStepSummary(title, stepKind, mergedInput, targetPath);
                var (formattedDetails, lineRange) = AgentActivityFormatter.FormatToolDetails(mergedInput, mergedOutput, stepKind, targetPath, locationLine);

                if (!stepMap.TryGetValue(id, out var step))
                {
                    step = new AgentStepItem
                    {
                        Id = id,
                        Kind = stepKind,
                        Summary = cleanSummary,
                        TargetPath = targetPath,
                        LineRange = lineRange,
                        Status = MapToolStatus(status),
                        Details = _redactor.Redact(formattedDetails)
                    };
                    stepMap[id] = step;
                    assistantMsg.Steps.Add(step);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        step.Kind = stepKind;
                        step.Summary = cleanSummary;
                    }
                    if (!string.IsNullOrWhiteSpace(targetPath))
                    {
                        step.TargetPath = targetPath;
                    }
                    step.Status = MapToolStatus(status);
                    if (!string.IsNullOrWhiteSpace(lineRange))
                    {
                        step.LineRange = lineRange;
                    }
                    if (!string.IsNullOrWhiteSpace(formattedDetails))
                    {
                        step.Details = _redactor.Redact(formattedDetails);
                    }
                }
                ctx.OnStepUpdated?.Invoke(step);
            };
            session.PermissionHandler = async (toolTitle, toolKind, argsPreview, optionsJson, token) =>
            {
                if (isChatOnly)
                {
                    return SelectOptionId(optionsJson, ToolApprovalDecision.Deny);
                }

                var policyToolName = ClassifyAcpToolName(toolKind, toolTitle);
                // Kirim argsPreview apa adanya saat tersedia agar JSON argumen & Unicode escape terdekode utuh oleh PermissionPolicy
                var commandInput = string.IsNullOrWhiteSpace(argsPreview) ? toolTitle : argsPreview;
                var risk = PermissionPolicy.Classify(policyToolName, commandInput);
                var canUseSessionApproval = PermissionPolicy.CanUseSessionApproval(risk);
                bool alreadyApproved;
                lock (ctx.SessionApprovedTools)
                {
                    alreadyApproved = canUseSessionApproval && ctx.SessionApprovedTools.Contains(toolTitle);
                }
                var needsAsk = PermissionPolicy.RequiresApproval(ctx.PermissionMode, risk) && !alreadyApproved;

                // Fail-closed: bila approval diperlukan namun tidak ada callback interaktif (mis. background automation), tolak eksekusi
                var decision = ToolApprovalDecision.Approve;
                if (needsAsk)
                {
                    if (ctx.OnApprovalRequested is null)
                    {
                        decision = ToolApprovalDecision.Deny;
                    }
                    else
                    {
                        decision = await ctx.OnApprovalRequested(new ToolApprovalRequest
                        {
                            ToolName = toolTitle,
                            ArgumentsPreview = argsPreview,
                            RiskLevel = risk
                        }, token);
                        if (decision == ToolApprovalDecision.ApproveSession && canUseSessionApproval)
                        {
                            lock (ctx.SessionApprovedTools)
                            {
                                ctx.SessionApprovedTools.Add(toolTitle);
                            }
                        }
                    }
                }

                var effectiveDecision = !canUseSessionApproval && decision == ToolApprovalDecision.ApproveSession
                    ? ToolApprovalDecision.Approve
                    : decision;

                return SelectOptionId(optionsJson, effectiveDecision);
            };

            WorkspaceDiffTracker.WorkspaceSnapshot? diffSnapshot = null;
            if (!isChatOnly && !string.IsNullOrWhiteSpace(ctx.WorkspaceRoot) && Directory.Exists(ctx.WorkspaceRoot))
            {
                try { diffSnapshot = await WorkspaceDiffTracker.CaptureSnapshotAsync(ctx.WorkspaceRoot, ct); }
                catch { }
            }

            var combinedSystemOverride = string.Join("\n\n", new[]
                {
                    ctx.ProjectContextPrompt?.Trim(),
                    ctx.SystemPromptOverride?.Trim(),
                    ctx.RequestInlineSessionTitle ? ConversationTitleService.InlineTitleInstruction : null
                }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            var promptBlocks = BuildAcpPromptBlocks(ctx.History, isChatOnly, ctx.DataDirectory, session.SupportsImagePrompt, combinedSystemOverride);
            var promptParams = new JsonObject
            {
                ["sessionId"] = session.SessionId,
                ["prompt"] = promptBlocks
            };

            using var cancelReg = ct.Register(() => _ = session.CancelAsync());
            try
            {
                await session.SendPromptRequestAsync("session/prompt", promptParams, TimeSpan.FromMinutes(15), TimeSpan.FromHours(3), ct);
                var flushed = subagentFilter.Flush();
                EmitCleanDelta(titleFilter.ProcessDelta(flushed));
                EmitCleanDelta(titleFilter.Flush());
            }
            catch (AgyAuthenticationRequiredException authEx)
            {
                var msg = $"> **Authentication Required:** {authEx.Message}\n\nOpen **Settings -> Accounts -> Antigravity CLI** and sign in with your Google account.";
                assistantMsg.IsError = true;
                contentBuilder.Append(msg);
                ctx.OnTextDelta?.Invoke(msg);
            }
            catch (InvalidOperationException rpcEx) when (TryFormatQuotaError(rpcEx.Message, ctx.ModelId, out var friendlyQuotaMsg))
            {
                // Tanpa auto-rotasi akun: laporkan limit kuota dengan jelas agar user memilih akun/model secara manual
                assistantMsg.IsError = true;
                contentBuilder.Append(friendlyQuotaMsg);
                ctx.OnTextDelta?.Invoke(friendlyQuotaMsg);
            }
            finally
            {
                await cancelReg.DisposeAsync();
                if (diffSnapshot is not null)
                {
                    try
                    {
                        var diffs = await WorkspaceDiffTracker.ComputeDiffsAsync(diffSnapshot, CancellationToken.None);
                        foreach (var diff in diffs)
                        {
                            var merged = WorkspaceDiffTracker.UpsertDiff(assistantMsg.FileDiffs, diff);
                            ctx.OnDiffRecorded?.Invoke(merged);
                        }
                    }
                    catch { }
                }
            }
        }

        sw.Stop();
        assistantMsg.Content = contentBuilder.ToString().Trim();
        assistantMsg.ReasoningContent = reasoningBuilder.ToString().Trim();
        assistantMsg.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
        return assistantMsg;
    }

    internal static bool TryFormatQuotaError(string? rawMessage, string? modelId, out string formattedMessage)
    {
        formattedMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(rawMessage)) return false;

        var is429 = rawMessage.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                    rawMessage.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
                    rawMessage.Contains("exceeded your current quota", StringComparison.OrdinalIgnoreCase) ||
                    rawMessage.Contains("quota limit", StringComparison.OrdinalIgnoreCase);
        if (!is429) return false;

        var modelLabel = string.IsNullOrWhiteSpace(modelId) ? "the selected model" : $"`{modelId}`";
        formattedMessage =
            $"> **Antigravity CLI Quota Limit Reached (HTTP 429):** The active Antigravity account reached its quota limit for {modelLabel}.\n\n" +
            "KryonDesk does not automatically rotate accounts. Wait for the quota window to reset, choose another model, or switch accounts manually in **Settings -> Accounts**.";
        return true;
    }

    internal static List<string> BuildServerArguments(
        bool useSandbox,
        bool disableTelemetry,
        bool dangerouslySkipPermissions,
        string? geminiDirOverride = null)
    {
        var args = new List<string> { "acp" };
        if (!string.IsNullOrWhiteSpace(geminiDirOverride))
        {
            args.Add("--gemini-dir");
            args.Add(geminiDirOverride.Trim());
        }
        if (useSandbox) args.Add("--sandbox");
        if (disableTelemetry) args.Add("--disable-telemetry");
        if (dangerouslySkipPermissions) args.Add("--dangerously-skip-permissions");
        return args;
    }

    internal static List<(string Id, string DisplayName)> ParseNewSessionModels(JsonElement? resultEl)
    {
        var configModels = new List<(string Id, string DisplayName)>();
        var seenConfig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddTo(List<(string Id, string DisplayName)> target, HashSet<string> seen, string? rawId, string? displayName = null)
        {
            if (string.IsNullOrWhiteSpace(rawId)) return;
            var trimmed = rawId.Trim();
            if (seen.Add(trimmed))
            {
                target.Add((trimmed, string.IsNullOrWhiteSpace(displayName) ? string.Empty : displayName.Trim()));
            }
        }

        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return configModels;

        if (obj.TryGetProperty("configOptions", out var cfgArr) && cfgArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var cfg in cfgArr.EnumerateArray())
            {
                if (cfg.ValueKind != JsonValueKind.Object) continue;
                var category = ReadStr(cfg, "category");
                var id = ReadStr(cfg, "id");
                if (!category.Equals("model", StringComparison.OrdinalIgnoreCase) &&
                    !id.Equals("model", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (cfg.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var opt in opts.EnumerateArray())
                    {
                        if (opt.ValueKind == JsonValueKind.Object)
                        {
                            var val = ReadStr(opt, "value");
                            if (string.IsNullOrWhiteSpace(val)) val = ReadStr(opt, "id");
                            var label = ReadStr(opt, "name");
                            if (string.IsNullOrWhiteSpace(label)) label = ReadStr(opt, "label");
                            if (string.IsNullOrWhiteSpace(val)) val = label;
                            AddTo(configModels, seenConfig, val, label);
                        }
                        else if (opt.ValueKind == JsonValueKind.String)
                        {
                            AddTo(configModels, seenConfig, opt.GetString());
                        }
                    }
                }
            }
        }

        if (configModels.Count > 0) return configModels;

        var rawAvailable = ParseRawAvailableModels(obj);
        return CollapseFlatModelVariants(rawAvailable).BaseModels;
    }

    internal static Dictionary<string, List<ThinkingEffort>> ParsePerModelEfforts(JsonElement? resultEl)
    {
        var result = new Dictionary<string, List<ThinkingEffort>>(StringComparer.OrdinalIgnoreCase);
        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return result;

        var rawAvailable = ParseRawAvailableModels(obj);
        if (rawAvailable.Count == 0) return result;

        var collapsed = CollapseFlatModelVariants(rawAvailable);
        foreach (var kv in collapsed.EffortsByBaseId)
        {
            if (kv.Value.Count > 0)
            {
                result[kv.Key] = kv.Value;
            }
        }
        return result;
    }

    internal static string ParseTierName(JsonElement? resultEl)
    {
        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return string.Empty;
        if (obj.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("antigravity", out var agy) && agy.ValueKind == JsonValueKind.Object &&
            agy.TryGetProperty("tier", out var tier) && tier.ValueKind == JsonValueKind.Object)
        {
            return ReadStr(tier, "name");
        }
        return string.Empty;
    }

    private static List<(string Id, string DisplayName)> ParseRawAvailableModels(JsonElement obj)
    {
        var list = new List<(string Id, string DisplayName)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? rawId, string? displayName = null)
        {
            if (string.IsNullOrWhiteSpace(rawId)) return;
            var trimmed = rawId.Trim();
            if (seen.Add(trimmed))
            {
                list.Add((trimmed, string.IsNullOrWhiteSpace(displayName) ? string.Empty : displayName.Trim()));
            }
        }

        if (obj.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Object)
        {
            if (modelsEl.TryGetProperty("availableModels", out var availEl) && availEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in availEl.EnumerateArray())
                {
                    if (m.ValueKind == JsonValueKind.Object)
                    {
                        var modelId = ReadStr(m, "modelId");
                        if (string.IsNullOrWhiteSpace(modelId)) modelId = ReadStr(m, "id");
                        var name = ReadStr(m, "name");
                        if (string.IsNullOrWhiteSpace(modelId)) modelId = name;
                        Add(modelId, name);
                    }
                    else if (m.ValueKind == JsonValueKind.String)
                    {
                        Add(m.GetString());
                    }
                }
            }

            if (modelsEl.TryGetProperty("currentModelId", out var curEl) && curEl.ValueKind == JsonValueKind.String)
            {
                Add(curEl.GetString());
            }
        }

        return list;
    }

    internal static (List<(string Id, string DisplayName)> BaseModels, Dictionary<string, List<ThinkingEffort>> EffortsByBaseId)
        CollapseFlatModelVariants(IReadOnlyList<(string Id, string DisplayName)> rawEntries)
    {
        var baseModels = new List<(string Id, string DisplayName)>();
        var seenBase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var effortsByBase = new Dictionary<string, List<ThinkingEffort>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawId, rawName) in rawEntries)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            var (baseId, parsedEffort) = SplitModelIdEffortSuffix(rawId.Trim());
            var candidateName = string.IsNullOrWhiteSpace(rawName) ? FormatModelName(baseId) : rawName.Trim();
            var baseName = StripDisplayNameEffortSuffix(candidateName, stripUnparenthesized: parsedEffort.HasValue);

            if (seenBase.Add(baseId))
            {
                baseModels.Add((baseId, baseName));
            }

            if (parsedEffort.HasValue)
            {
                if (!effortsByBase.TryGetValue(baseId, out var list))
                {
                    list = [];
                    effortsByBase[baseId] = list;
                }
                if (!list.Contains(parsedEffort.Value))
                {
                    list.Add(parsedEffort.Value);
                }
            }
        }

        foreach (var kv in effortsByBase)
        {
            kv.Value.Sort((a, b) => a.CompareTo(b));
        }

        return (baseModels, effortsByBase);
    }

    internal static (string BaseId, ThinkingEffort? Effort) SplitModelIdEffortSuffix(string modelId)
    {
        var suffixes = new (string Suffix, ThinkingEffort Effort)[]
        {
            ("-xhigh", ThinkingEffort.ExtraHigh),
            ("-extra", ThinkingEffort.ExtraHigh),
            ("-max", ThinkingEffort.Max),
            ("-high", ThinkingEffort.High),
            ("-medium", ThinkingEffort.Medium),
            ("-low", ThinkingEffort.Low)
        };

        foreach (var (suffix, effort) in suffixes)
        {
            if (modelId.Length > suffix.Length && modelId.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return (modelId[..^suffix.Length], effort);
            }
        }

        return (modelId, null);
    }

    internal static string StripDisplayNameEffortSuffix(string displayName, bool stripUnparenthesized = false)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return string.Empty;
        var trimmed = displayName.Trim();
        var parenthesizedSuffixes = new[] { " (Low)", " (Medium)", " (High)", " (XHigh)", " (Extra)", " (Extra High)", " (Max)" };
        foreach (var s in parenthesizedSuffixes)
        {
            if (trimmed.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^s.Length].Trim();
            }
        }

        if (stripUnparenthesized)
        {
            var plainSuffixes = new[] { " Extra High", " XHigh", " Extra", " Medium", " High", " Low", " Max" };
            foreach (var s in plainSuffixes)
            {
                if (trimmed.Length > s.Length && trimmed.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed[..^s.Length].Trim();
                }
            }
        }

        return trimmed;
    }

    internal static List<string> ParseConfigOptionValues(JsonElement? resultEl, string targetConfigId)
    {
        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return values;
        if (!obj.TryGetProperty("configOptions", out var cfgArr) || cfgArr.ValueKind != JsonValueKind.Array) return values;

        foreach (var cfg in cfgArr.EnumerateArray())
        {
            if (cfg.ValueKind != JsonValueKind.Object) continue;
            var id = ReadStr(cfg, "id");
            var cat = ReadStr(cfg, "category");
            if (!id.Equals(targetConfigId, StringComparison.OrdinalIgnoreCase) &&
                !cat.Equals(targetConfigId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (cfg.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in opts.EnumerateArray())
                {
                    string val = opt.ValueKind == JsonValueKind.String
                        ? opt.GetString() ?? string.Empty
                        : ReadStr(opt, "value");
                    if (string.IsNullOrWhiteSpace(val) && opt.ValueKind == JsonValueKind.Object)
                    {
                        val = ReadStr(opt, "id");
                    }
                    if (!string.IsNullOrWhiteSpace(val) && seen.Add(val.Trim()))
                    {
                        values.Add(val.Trim());
                    }
                }
            }
        }

        return values;
    }

    internal static List<string> ParseAvailableModes(JsonElement? resultEl)
    {
        var list = ParseConfigOptionValues(resultEl, "mode");
        var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);

        if (resultEl is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("modes", out var modesEl) && modesEl.ValueKind == JsonValueKind.Object &&
            modesEl.TryGetProperty("availableModes", out var avail) && avail.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in avail.EnumerateArray())
            {
                var id = m.ValueKind == JsonValueKind.String ? m.GetString() : ReadStr(m, "id");
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id.Trim()))
                {
                    list.Add(id.Trim());
                }
            }
        }

        return list;
    }

    internal static string? ResolveThoughtLevelValue(ThinkingEffort effort, IReadOnlyList<string> availableOptions)
    {
        if (effort == ThinkingEffort.Standard) return null;

        string[] candidates = effort switch
        {
            ThinkingEffort.Low => ["low", "Low"],
            ThinkingEffort.Medium => ["medium", "Medium"],
            ThinkingEffort.High => ["high", "High"],
            ThinkingEffort.ExtraHigh => ["xhigh", "extra", "Extra", "extra_high"],
            ThinkingEffort.Max => ["max", "Max", "xhigh", "extra", "Extra", "high", "High"],
            _ => []
        };

        if (availableOptions.Count > 0)
        {
            foreach (var cand in candidates)
            {
                var match = availableOptions.FirstOrDefault(o => o.Equals(cand, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
            return null;
        }

        return candidates.FirstOrDefault();
    }

    private static List<ThinkingEffort> MapThoughtLevelOptions(IReadOnlyList<string> options)
    {
        var result = new List<ThinkingEffort>();
        foreach (var opt in options)
        {
            var mapped = opt.Trim().ToLowerInvariant() switch
            {
                "none" or "off" or "standard" => ThinkingEffort.Standard,
                "low" => ThinkingEffort.Low,
                "medium" or "med" => ThinkingEffort.Medium,
                "high" => ThinkingEffort.High,
                "extra" or "xhigh" or "extra_high" => ThinkingEffort.ExtraHigh,
                "max" => ThinkingEffort.Max,
                _ => (ThinkingEffort?)null
            };
            if (mapped.HasValue && !result.Contains(mapped.Value))
            {
                result.Add(mapped.Value);
            }
        }

        return result.Count > 0 ? result : [ThinkingEffort.Standard];
    }

    internal static (string Path, int? Line) ParseToolCallLocation(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return (string.Empty, null);
        var updateEl = paramsEl.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object ? u : paramsEl;
        if (!updateEl.TryGetProperty("locations", out var locsEl) || locsEl.ValueKind != JsonValueKind.Array)
        {
            return (string.Empty, null);
        }

        foreach (var loc in locsEl.EnumerateArray())
        {
            if (loc.ValueKind != JsonValueKind.Object) continue;
            var path = ReadStr(loc, "path");
            if (string.IsNullOrWhiteSpace(path)) path = ReadStr(loc, "uri");
            int? line = loc.TryGetProperty("line", out var lineEl) && lineEl.ValueKind == JsonValueKind.Number && lineEl.TryGetInt32(out var lVal) && lVal > 0
                ? lVal
                : null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                return (AgentActivityFormatter.NormalizePathString(path), line);
            }
        }

        return (string.Empty, null);
    }

    internal static (string Kind, string Text, string ToolId, string ToolTitle, string ToolKind, string ToolStatus, string ToolDetails, string ToolOutput)
        ParseSessionUpdate(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return ("unknown", "", "", "", "", "", "", "");
        var updateEl = paramsEl.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object ? u : paramsEl;
        var type = ReadStr(updateEl, "sessionUpdate");
        if (string.IsNullOrWhiteSpace(type)) type = ReadStr(updateEl, "type");

        switch (type.ToLowerInvariant())
        {
            case "agent_message_chunk":
            case "message_chunk":
                return ("text", ExtractContentText(updateEl), "", "", "", "", "", "");
            case "agent_thought_chunk":
            case "thought_chunk":
                return ("thought", ExtractContentText(updateEl), "", "", "", "", "", "");
            case "tool_call":
            case "tool_call_update":
                var id = ReadStr(updateEl, "toolCallId");
                if (string.IsNullOrWhiteSpace(id)) id = Guid.NewGuid().ToString("N")[..8];
                var title = ReadStr(updateEl, "title");
                var kind = ReadStr(updateEl, "kind");
                var status = ReadStr(updateEl, "status");
                var rawInput = updateEl.TryGetProperty("rawInput", out var raw) && raw.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? raw.GetRawText()
                    : (updateEl.TryGetProperty("input", out var inp) && inp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? inp.GetRawText() : string.Empty);
                var rawOutput = updateEl.TryGetProperty("rawOutput", out var rawOut) && rawOut.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? (rawOut.ValueKind == JsonValueKind.String ? rawOut.GetString() ?? string.Empty : rawOut.GetRawText())
                    : ExtractContentText(updateEl);
                return ("tool", "", id, title, kind, status, rawInput, rawOutput);
            default:
                return ("unknown", "", "", "", "", "", "", "");
        }
    }

    private async Task ConfigureSessionAsync(
        AcpProcessSession session,
        string? modelId,
        ThinkingEffort effort,
        PermissionMode permissionMode,
        bool isChatOnly,
        CancellationToken ct)
    {
        var confirmedModel = string.Empty;
        var confirmedThought = string.Empty;

        if (!IsAutoModel(modelId))
        {
            var trimmedModel = modelId!.Trim();
            try
            {
                JsonElement? modelResp;
                if (session.HasConfigOption("model"))
                {
                    modelResp = await session.SendRequestAsync("session/set_config_option", new JsonObject
                    {
                        ["sessionId"] = session.SessionId,
                        ["configId"] = "model",
                        ["value"] = trimmedModel
                    }, TimeSpan.FromSeconds(10), ct);
                }
                else
                {
                    modelResp = await session.SendRequestAsync("session/set_model", new JsonObject
                    {
                        ["sessionId"] = session.SessionId,
                        ["modelId"] = trimmedModel
                    }, TimeSpan.FromSeconds(10), ct);
                }

                if (modelResp is { ValueKind: JsonValueKind.Object } respObj &&
                    respObj.TryGetProperty("configOptions", out var cfgArr) &&
                    cfgArr.ValueKind == JsonValueKind.Array)
                {
                    session.ReplaceConfigOptionIds(modelResp);
                    session.ThoughtLevelOptions = ParseConfigOptionValues(modelResp, "thought_level");
                    confirmedModel = ParseConfigCurrentValue(modelResp, "model");
                    confirmedThought = ParseConfigCurrentValue(modelResp, "thought_level");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn("AgyACP", $"Could not apply model '{trimmedModel}': {ex.Message}");
            }
        }

        var thoughtValue = ResolveThoughtLevelValue(effort, session.ThoughtLevelOptions);
        if (!string.IsNullOrWhiteSpace(thoughtValue) && session.HasConfigOption("thought_level"))
        {
            try
            {
                var thoughtResp = await session.SendRequestAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = session.SessionId,
                    ["configId"] = "thought_level",
                    ["value"] = thoughtValue
                }, TimeSpan.FromSeconds(10), ct);

                if (thoughtResp is { ValueKind: JsonValueKind.Object })
                {
                    var actualModel = ParseConfigCurrentValue(thoughtResp, "model");
                    var actualThought = ParseConfigCurrentValue(thoughtResp, "thought_level");
                    if (!string.IsNullOrWhiteSpace(actualModel)) confirmedModel = actualModel;
                    if (!string.IsNullOrWhiteSpace(actualThought)) confirmedThought = actualThought;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn("AgyACP", $"Could not apply thought_level '{thoughtValue}': {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(confirmedModel))
        {
            var thoughtInfo = string.IsNullOrWhiteSpace(confirmedThought) ? "none" : confirmedThought;
            _log.Info("AgyACP", $"Confirmed active session config: model={confirmedModel}, thought_level={thoughtInfo}");
        }

        if (!isChatOnly && session.AvailableModes.Count > 0)
        {
            string? desiredMode = permissionMode switch
            {
                PermissionMode.Auto => session.AvailableModes.FirstOrDefault(m => m.Equals("auto", StringComparison.OrdinalIgnoreCase))
                                       ?? session.AvailableModes.FirstOrDefault(m => m.Equals("accept-edits", StringComparison.OrdinalIgnoreCase)),
                PermissionMode.Turbo => session.AvailableModes.FirstOrDefault(m => m.Equals("accept-edits", StringComparison.OrdinalIgnoreCase))
                                        ?? session.AvailableModes.FirstOrDefault(m => m.Equals("auto", StringComparison.OrdinalIgnoreCase)),
                _ => session.AvailableModes.FirstOrDefault(m => m.Equals("default", StringComparison.OrdinalIgnoreCase))
            };

            if (!string.IsNullOrWhiteSpace(desiredMode))
            {
                try
                {
                    await session.SendRequestAsync("session/set_mode", new JsonObject
                    {
                        ["sessionId"] = session.SessionId,
                        ["modeId"] = desiredMode
                    }, TimeSpan.FromSeconds(10), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warn("AgyACP", $"Could not apply mode '{desiredMode}': {ex.Message}");
                }
            }
        }
    }

    internal static string ParseConfigCurrentValue(JsonElement? resultEl, string targetConfigId)
    {
        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return string.Empty;
        if (!obj.TryGetProperty("configOptions", out var arr) || arr.ValueKind != JsonValueKind.Array) return string.Empty;
        foreach (var cfg in arr.EnumerateArray())
        {
            if (cfg.ValueKind != JsonValueKind.Object) continue;
            var id = ReadStr(cfg, "id");
            var cat = ReadStr(cfg, "category");
            if (id.Equals(targetConfigId, StringComparison.OrdinalIgnoreCase) ||
                cat.Equals(targetConfigId, StringComparison.OrdinalIgnoreCase))
            {
                return ReadStr(cfg, "currentValue");
            }
        }
        return string.Empty;
    }

    private async Task<AcpProcessSession> StartSessionProcessAsync(
        string exePath,
        string cwd,
        JsonArray mcpServers,
        string? accountId,
        AppSettings? settings,
        bool dangerouslySkipPermissions,
        CancellationToken ct)
    {
        _paths.EnsureDirectories();
        var useSandbox = settings?.AgyUseSandbox ?? false;
        var disableTelemetry = settings?.AgyDisableTelemetry ?? false;

        // Isolasi setiap akun Google ke data/accounts/agy/<accountId>/.gemini/ tanpa mengubah USERPROFILE agar tool git/dotnet/gh tetap memakai profil sistem
        AgyCliBinaryService.EnsureAccountHomePrepared(_paths, accountId);
        var geminiDirOverride = _paths.GetAgyAccountGeminiDirectory(accountId);

        var args = BuildServerArguments(useSandbox, disableTelemetry, dangerouslySkipPermissions, geminiDirOverride);
        var isBatch = exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                      exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo(isBatch ? "cmd.exe" : exePath)
        {
            WorkingDirectory = Directory.Exists(cwd) ? cwd : _paths.AppDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (isBatch)
        {
            psi.Arguments = BuildCmdBatchArguments(exePath, args);
        }
        else
        {
            foreach (var a in args) psi.ArgumentList.Add(a);
        }

        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        psi.Environment["AGY_UNIFIED_LOGIN"] = "0";
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
        psi.Environment.Remove("GEMINI_API_KEY");
        psi.Environment.Remove("GOOGLE_GEMINI_BASE_URL");

        _log.Info("AgyACP", $"Starting {Path.GetFileName(exePath)} {string.Join(' ', args)} (account={accountId ?? "default"})");
        var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            throw new InvalidOperationException("Failed to start Antigravity CLI ACP process.");
        }

        proc.StandardInput.NewLine = "\n";

        var session = new AcpProcessSession(proc, _redactor, _log);
        session.StartReaders();

        try
        {
            var initParams = new JsonObject
            {
                ["protocolVersion"] = AcpProtocolVersion,
                ["clientCapabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "KryonDesk", ["version"] = GitHubUpdateService.CurrentVersion }
            };
            var initResp = await session.SendRequestAsync("initialize", initParams, TimeSpan.FromSeconds(25), ct);
            session.SupportsImagePrompt = ParseSupportsImagePrompt(initResp);

            var newSessionParams = new JsonObject
            {
                ["cwd"] = cwd,
                ["mcpServers"] = mcpServers
            };
            var sessionResp = await session.SendRequestAsync("session/new", newSessionParams, TimeSpan.FromSeconds(30), ct);
            session.SessionId = ReadStr(sessionResp, "sessionId");
            session.AvailableModels = ParseNewSessionModels(sessionResp);
            session.PerModelEfforts = ParsePerModelEfforts(sessionResp);
            session.ThoughtLevelOptions = ParseConfigOptionValues(sessionResp, "thought_level");
            session.AvailableModes = ParseAvailableModes(sessionResp);
            session.TierName = ParseTierName(sessionResp);
            session.ReplaceConfigOptionIds(sessionResp);

            if (string.IsNullOrWhiteSpace(session.SessionId))
            {
                throw new InvalidOperationException("Antigravity CLI ACP returned an empty sessionId.");
            }
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    internal static bool ParseSupportsImagePrompt(JsonElement? initResp)
    {
        if (initResp is not { ValueKind: JsonValueKind.Object } root) return true;
        if (root.TryGetProperty("agentCapabilities", out var caps) && caps.ValueKind == JsonValueKind.Object &&
            caps.TryGetProperty("promptCapabilities", out var promptCaps) && promptCaps.ValueKind == JsonValueKind.Object &&
            promptCaps.TryGetProperty("image", out var imgEl) &&
            (imgEl.ValueKind == JsonValueKind.True || imgEl.ValueKind == JsonValueKind.False))
        {
            return imgEl.GetBoolean();
        }
        return true;
    }

    internal static JsonArray BuildAcpPromptBlocks(
        List<ChatMessage> history,
        bool isChatOnly,
        string dataDirectory,
        bool supportsImagePrompt,
        string? systemPromptOverride = null)
    {
        var promptText = BuildPromptFromHistory(history, dataDirectory, supportsImagePrompt);
        var prefixParts = new List<string>();
        if (isChatOnly)
        {
            prefixParts.Add("[Chat-only mode: answer conversationally without editing files or running shell commands.]");
        }
        if (!string.IsNullOrWhiteSpace(systemPromptOverride))
        {
            prefixParts.Add($"[User Instructions]\n{systemPromptOverride.Trim()}");
        }
        if (prefixParts.Count > 0)
        {
            promptText = string.Join("\n\n", prefixParts) + "\n\n" + promptText;
        }

        var blocks = new JsonArray();
        if (!string.IsNullOrEmpty(promptText) || !supportsImagePrompt)
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = promptText });
        }

        if (supportsImagePrompt)
        {
            var lastUser = history.LastOrDefault(m => m.Role == "user");
            if (lastUser is not null)
            {
                foreach (var att in lastUser.Attachments.Where(a => a.Kind == AttachmentKind.Image))
                {
                    var img = ImageAttachmentHelper.TryLoadImageContent(att, dataDirectory);
                    if (img is not null)
                    {
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = img.Base64Data,
                            ["mimeType"] = img.MimeType
                        });
                    }
                }
            }
        }

        if (blocks.Count == 0)
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "Please inspect the attached image." });
        }

        return blocks;
    }

    private static string BuildPromptFromHistory(List<ChatMessage> history, string dataDirectory, bool supportsImagePrompt)
    {
        var lastUser = history.LastOrDefault(m => m.Role == "user");
        if (lastUser is null) return string.Empty;

        var sb = new StringBuilder();
        var prevMessages = history.TakeWhile(m => m != lastUser).TakeLast(10).ToList();
        if (prevMessages.Count > 0)
        {
            sb.AppendLine("[Recent Conversation Context]");
            foreach (var m in prevMessages)
            {
                var snippet = m.Content.Length > 2400 ? m.Content[..2400] + "..." : m.Content;
                sb.AppendLine($"{m.Role}: {snippet}");
                if (m.Attachments.Count > 0)
                {
                    var attSummary = string.Join(", ", m.Attachments.Take(6).Select(a => a.Label));
                    sb.AppendLine($"  [Attachments: {attSummary}]");
                }
                if (m.FileDiffs.Count > 0)
                {
                    var diffSummary = string.Join(", ", m.FileDiffs.Take(8).Select(d => $"{d.RelativePath} (+{d.AddedLines}/-{d.RemovedLines})"));
                    sb.AppendLine($"  [Edited Files: {diffSummary}]");
                }
            }
            sb.AppendLine("[Current Request]");
        }

        sb.Append(lastUser.Content);
        var nonImages = lastUser.Attachments.Where(a => a.Kind != AttachmentKind.Image).ToList();
        var imageAtts = lastUser.Attachments.Where(a => a.Kind == AttachmentKind.Image).ToList();
        var imageNotes = new List<string>();

        foreach (var img in imageAtts)
        {
            var resolved = ImageAttachmentHelper.ResolveAttachmentPath(img.Path, dataDirectory);
            if (!supportsImagePrompt)
            {
                imageNotes.Add($"- Image: {img.Label} ({resolved})");
            }
            else if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            {
                imageNotes.Add($"- [Image unavailable: {img.Label}]");
            }
        }

        if (nonImages.Count > 0 || imageNotes.Count > 0)
        {
            sb.AppendLine("\n\n[Attached Context]");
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
            foreach (var note in imageNotes)
            {
                sb.AppendLine(note);
            }
        }
        return sb.ToString();
    }

    internal static JsonArray BuildMcpServersPayload(
        List<McpPluginConfig> plugins,
        JsonObject? bridgeEntry = null,
        AppLogService? log = null)
    {
        var arr = new JsonArray();

        // Saat bridge aktif, seluruh custom MCP plugins (Stdio & HTTP) diarahkan melalui bridge dengan penegakan policy Off/Ask
        if (bridgeEntry is not null)
        {
            arr.Add(bridgeEntry);
            var enabledCount = plugins.Count(x => x.Enabled);
            if (enabledCount > 0)
            {
                log?.Info("AgyACP", $"Routing {enabledCount} active custom MCP plugin(s) (Stdio & HTTP) through bridge '{AcpConnectorBridgeHelper.BridgeServerName}' with policy enforcement.");
            }
            return arr;
        }

        // Mode fallback tanpa bridge: hanya kirim Stdio yang tidak memiliki policy Off/Ask dan catat warning untuk plugin yang dilewati
        foreach (var p in plugins.Where(x => x.Enabled))
        {
            if (p.Transport == McpTransport.Http)
            {
                log?.Warn("AgyACP", $"Skipping HTTP MCP plugin '{p.Name}' because ACP connector bridge is unavailable.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(p.Command))
            {
                continue;
            }

            if (HasRestrictedToolPolicies(p))
            {
                log?.Warn("AgyACP", $"Skipping direct Stdio MCP plugin '{p.Name}' because ACP bridge is unavailable and the plugin has Off/Ask tool policies.");
                continue;
            }

            var argsArr = new JsonArray();
            foreach (var a in SplitCommandLineArguments(p.Arguments))
            {
                argsArr.Add(a);
            }

            var envArr = new JsonArray();
            foreach (var kv in p.EnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    envArr.Add(new JsonObject
                    {
                        ["name"] = kv.Key.Trim(),
                        ["value"] = kv.Value ?? string.Empty
                    });
                }
            }

            arr.Add(new JsonObject
            {
                ["name"] = p.Name,
                ["command"] = p.Command,
                ["args"] = argsArr,
                ["env"] = envArr
            });
        }
        return arr;
    }

    internal static bool HasRestrictedToolPolicies(McpPluginConfig plugin)
    {
        if (plugin.ReadGroupDefault is ConnectorActionPermission.Off or ConnectorActionPermission.Ask)
        {
            return true;
        }
        if (plugin.WriteDeleteGroupDefault is ConnectorActionPermission.Off or ConnectorActionPermission.Ask)
        {
            return true;
        }
        if (plugin.ActionOverrides.Values.Any(v => v is ConnectorActionPermission.Off or ConnectorActionPermission.Ask))
        {
            return true;
        }
        if (plugin.DiscoveredTools.Any(t =>
            ConnectorPolicyEvaluator.GetEffectivePermission(plugin, t) is ConnectorActionPermission.Off or ConnectorActionPermission.Ask))
        {
            return true;
        }
        return false;
    }

    internal static List<string> SplitCommandLineArguments(string? rawArgs)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawArgs)) return result;

        var current = new StringBuilder();
        char activeQuote = '\0';
        var hasToken = false;

        for (var i = 0; i < rawArgs.Length; i++)
        {
            var ch = rawArgs[i];
            if (activeQuote != '\0')
            {
                if (ch == '\\' && i + 1 < rawArgs.Length && rawArgs[i + 1] == activeQuote)
                {
                    var looksLikeWindowsPath = current.Length >= 2 && char.IsLetter(current[0]) && current[1] == ':';
                    var followedByBoundary = i + 2 >= rawArgs.Length || char.IsWhiteSpace(rawArgs[i + 2]);
                    if (looksLikeWindowsPath && followedByBoundary)
                    {
                        current.Append(ch);
                        activeQuote = '\0';
                        i++;
                    }
                    else
                    {
                        current.Append(rawArgs[++i]);
                    }
                }
                else if (ch == '\\' && i + 1 < rawArgs.Length && rawArgs[i + 1] == '\\')
                {
                    if (current.Length == 0)
                    {
                        current.Append("\\\\");
                        i++;
                    }
                    else
                    {
                        current.Append(rawArgs[++i]);
                    }
                }
                else if (ch == activeQuote)
                {
                    activeQuote = '\0';
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                activeQuote = ch;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else if (ch == '\\' && i + 1 < rawArgs.Length && (rawArgs[i + 1] is '"' or '\''))
            {
                current.Append(rawArgs[++i]);
                hasToken = true;
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }

        if (hasToken) result.Add(current.ToString());
        return result;
    }

    internal static string BuildCmdBatchArguments(string batchPath, IReadOnlyList<string> args)
    {
        static void ValidateCmdToken(string token, string paramName)
        {
            if (token.IndexOfAny(['"', '\r', '\n', '\0', '%']) >= 0)
            {
                throw new ArgumentException($"Unsafe character detected in cmd.exe argument for {paramName}.", paramName);
            }
        }

        ValidateCmdToken(batchPath, nameof(batchPath));

        var sb = new StringBuilder("/d /v:off /c \"");
        sb.Append('"').Append(batchPath).Append('"');
        foreach (var arg in args)
        {
            ValidateCmdToken(arg, nameof(args));
            sb.Append(' ');
            if (arg.Length == 0 || arg.Any(ch => char.IsWhiteSpace(ch) || ch is '&' or '|' or '<' or '>' or '^' or '(' or ')' or ';'))
            {
                sb.Append('"').Append(arg).Append('"');
            }
            else
            {
                sb.Append(arg);
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static string ClassifyAcpToolName(string? kind, string? title)
    {
        var k = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (k is "read" or "view") return "read_file";
        if (k is "search" or "find" or "grep" or "list") return "search_files";
        if (k is "edit" or "write" or "create") return "edit_file";
        if (k is "execute" or "shell" or "command" or "terminal" or "bash") return "run_command";

        var t = (title ?? string.Empty).Trim().ToLowerInvariant();
        if (t.StartsWith("read ") || t.StartsWith("view ") || t.StartsWith("viewing ")) return "read_file";
        if (t.StartsWith("search ") || t.StartsWith("find ") || t.StartsWith("list ")) return "search_files";
        if (t.StartsWith("edit ") || t.StartsWith("write ") || t.StartsWith("create ")) return "edit_file";
        if (t.StartsWith("run ") || t.Contains("command") || t.Contains("shell") || t.Contains("terminal") || t.Contains("powershell")) return "run_command";
        return string.IsNullOrWhiteSpace(k) ? "unknown_tool" : k;
    }

    internal static string? SelectOptionId(JsonElement optionsEl, ToolApprovalDecision decision)
    {
        if (optionsEl.ValueKind != JsonValueKind.Array || decision == ToolApprovalDecision.Deny)
        {
            return FindOption(optionsEl, "reject_once", "reject_always", "reject", "deny");
        }
        if (decision == ToolApprovalDecision.ApproveSession)
        {
            return FindOption(optionsEl, "allow_always", "allow_once", "allow");
        }
        return FindOption(optionsEl, "allow_once", "allow");
    }

    internal static string? FindOption(JsonElement optionsEl, params string[] preferredKinds)
    {
        if (optionsEl.ValueKind != JsonValueKind.Array) return null;
        foreach (var k in preferredKinds)
        {
            foreach (var opt in optionsEl.EnumerateArray())
            {
                var kind = ReadStr(opt, "kind").Trim();
                var id = ReadStr(opt, "optionId");
                if (string.IsNullOrWhiteSpace(id)) id = ReadStr(opt, "id");
                if (!string.IsNullOrWhiteSpace(id) && kind.Equals(k, StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }
        }
        return null;
    }

    public static string NormalizeModelDisplayName(string id, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return (displayName ?? string.Empty).Trim();
        }

        var trimmedId = id.Trim();
        if (IsAutoModel(trimmedId))
        {
            return string.IsNullOrWhiteSpace(displayName) ? AutoModelDisplayName : displayName.Trim();
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            return FormatModelName(trimmedId);
        }

        var trimmedName = displayName.Trim();
        var (baseId, _) = SplitModelIdEffortSuffix(trimmedId);
        var rawLowerBase = baseId.Replace('-', ' ').Replace('_', ' ');
        var strippedLower = StripDisplayNameEffortSuffix(trimmedName, stripUnparenthesized: true);

        // Perbaiki otomatis nama cache lama yang tercemar ID mentah huruf kecil / suffix ganda
        if (trimmedName.Equals(trimmedId, StringComparison.OrdinalIgnoreCase) ||
            (trimmedName == trimmedName.ToLowerInvariant() && strippedLower.Equals(rawLowerBase, StringComparison.OrdinalIgnoreCase)))
        {
            return FormatModelName(baseId);
        }

        return StripDisplayNameEffortSuffix(trimmedName, stripUnparenthesized: false);
    }

    internal static string FormatModelName(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        var trimmed = id.Trim();
        if (trimmed.Equals("gemini-pro-orchestrator", StringComparison.OrdinalIgnoreCase))
        {
            return "Orchestrator (Carbon)";
        }
        if (trimmed.StartsWith("gemini-pro-orchestrator-", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed["gemini-pro-orchestrator-".Length..];
            var formattedVariant = FormatTokenizedName(suffix);
            return string.IsNullOrWhiteSpace(formattedVariant) ? "Orchestrator" : $"Orchestrator ({formattedVariant})";
        }

        var (baseId, _) = SplitModelIdEffortSuffix(trimmed);
        return FormatTokenizedName(baseId);
    }

    private static string FormatTokenizedName(string raw)
    {
        var tokens = raw.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return raw.Trim();

        var formatted = new List<string>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (i + 1 < tokens.Length &&
                token.All(char.IsDigit) &&
                tokens[i + 1].All(char.IsDigit))
            {
                formatted.Add($"{token}.{tokens[i + 1]}");
                i++;
                continue;
            }

            if (token.Equals("gpt", StringComparison.OrdinalIgnoreCase))
            {
                formatted.Add("GPT");
            }
            else if (token.Length > 1)
            {
                formatted.Add(char.ToUpperInvariant(token[0]) + token[1..].ToLowerInvariant());
            }
            else
            {
                formatted.Add(token.ToUpperInvariant());
            }
        }

        return string.Join(' ', formatted);
    }

    private static AgentStepKind MapToolKind(string kind, string title)
        => AgentActivityFormatter.ClassifyAcpToolKind(kind, title);

    private static AgentStepStatus MapToolStatus(string status) => status.ToLowerInvariant() switch
    {
        "completed" or "done" or "succeeded" => AgentStepStatus.Completed,
        "failed" or "error" => AgentStepStatus.Failed,
        "denied" or "cancelled" => AgentStepStatus.Denied,
        _ => AgentStepStatus.Running
    };

    private static string ExtractContentText(JsonElement el)
    {
        if (!el.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind == JsonValueKind.Object) return ReadStr(content, "text");
        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object) sb.Append(ReadStr(part, "text"));
                else if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
            }
            return sb.ToString();
        }
        return string.Empty;
    }

    private static string ReadStr(JsonElement? el, string prop)
    {
        if (el is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty(prop, out var val) &&
            val.ValueKind == JsonValueKind.String)
        {
            return val.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private sealed class AcpProcessSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly SecretRedactor _redactor;
        private readonly AppLogService _log;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
        private readonly ConcurrentQueue<string> _recentStderr = new();
        private readonly HashSet<string> _configOptionIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<int, Task> _inFlightHandlers = new();
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private int _nextHandlerId;
        private long _nextId;
        private int _disposed;
        private volatile string? _readerExitError;
        private AcpActivityTimeout? _activePromptTimeout;

        public string SessionId { get; set; } = string.Empty;
        public List<(string Id, string DisplayName)> AvailableModels { get; set; } = [];
        public Dictionary<string, List<ThinkingEffort>> PerModelEfforts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ThoughtLevelOptions { get; set; } = [];
        public List<string> AvailableModes { get; set; } = [];
        public string TierName { get; set; } = string.Empty;
        public bool SupportsImagePrompt { get; set; } = true;
        public Action<string>? OnTextDelta { get; set; }
        public Action<string>? OnReasoningDelta { get; set; }
        public Action<string, string, string, string, string, string, string, int?>? OnToolCallUpdate { get; set; }
        public Action<List<PlanStepItem>>? OnPlanUpdated { get; set; }
        public Func<string, string, string, JsonElement, CancellationToken, Task<string?>>? PermissionHandler { get; set; }

        public AcpProcessSession(Process process, SecretRedactor redactor, AppLogService log)
        {
            _process = process;
            _redactor = redactor;
            _log = log;
        }

        public bool HasConfigOption(string id) => _configOptionIds.Contains(id);

        public void ReplaceConfigOptionIds(JsonElement? resultEl)
        {
            _configOptionIds.Clear();
            if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return;
            if (!obj.TryGetProperty("configOptions", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var cfg in arr.EnumerateArray())
            {
                if (cfg.ValueKind != JsonValueKind.Object) continue;
                var id = ReadStr(cfg, "id");
                if (!string.IsNullOrWhiteSpace(id)) _configOptionIds.Add(id);
            }
        }

        public void StartReaders()
        {
            _stdoutTask = Task.Run(ReadStdoutAsync);
            _stderrTask = Task.Run(ReadStderrAsync);
        }

        private void TrackHandlerTask(Func<Task> work)
        {
            var hid = Interlocked.Increment(ref _nextHandlerId);
            var task = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _log.Warn("AgyACP", $"Inbound RPC handler error: {ex.Message}"); }
                finally { _inFlightHandlers.TryRemove(hid, out _); }
            });
            _inFlightHandlers[hid] = task;
        }

        public async Task<JsonElement?> SendPromptRequestAsync(
            string method,
            JsonObject paramsObj,
            TimeSpan idleTimeout,
            TimeSpan maxTotalTimeout,
            CancellationToken ct)
        {
            if (_readerExitError is { } earlyExit)
            {
                throw new InvalidOperationException(earlyExit);
            }

            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            if (_readerExitError is { } postRegExit)
            {
                _pending.TryRemove(id, out _);
                throw new InvalidOperationException(postRegExit);
            }

            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = paramsObj
            };

            using var activityTimeout = new AcpActivityTimeout(
                $"ACP request '{method}'",
                idleTimeout,
                maxTotalTimeout,
                ex => tcs.TrySetException(ex));

            Volatile.Write(ref _activePromptTimeout, activityTimeout);
            try
            {
                await WriteLineAsync(payload.ToJsonString(), ct);
                using var userReg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task;
            }
            finally
            {
                Interlocked.CompareExchange(ref _activePromptTimeout, null, activityTimeout);
                _pending.TryRemove(id, out _);
            }
        }

        public async Task<JsonElement?> SendRequestAsync(string method, JsonObject paramsObj, TimeSpan timeout, CancellationToken ct)
        {
            if (_readerExitError is { } earlyExit)
            {
                throw new InvalidOperationException(earlyExit);
            }

            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            // Cek ulang _readerExitError sesudah registrasi _pending untuk mencegah missed-wakeup race
            if (_readerExitError is { } postRegExit)
            {
                _pending.TryRemove(id, out _);
                throw new InvalidOperationException(postRegExit);
            }

            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = paramsObj
            };

            try
            {
                await WriteLineAsync(payload.ToJsonString(), ct);

                using var timeoutCts = new CancellationTokenSource(timeout);
                using var userReg = ct.Register(() => tcs.TrySetCanceled(ct));
                using var timeoutReg = timeoutCts.Token.Register(() =>
                    tcs.TrySetException(new TimeoutException($"ACP request '{method}' timed out after {timeout.TotalSeconds:0.#}s.")));

                return await tcs.Task;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public Task CancelAsync()
        {
            if (string.IsNullOrWhiteSpace(SessionId) || Volatile.Read(ref _disposed) != 0)
            {
                return Task.CompletedTask;
            }

            // Lacak CancelAsync di _inFlightHandlers agar DisposeAsync menunggu selesai sebelum men-dispose _writeLock
            var hid = Interlocked.Increment(ref _nextHandlerId);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightHandlers[hid] = tcs.Task;

            if (Volatile.Read(ref _disposed) != 0)
            {
                _inFlightHandlers.TryRemove(hid, out _);
                return Task.CompletedTask;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var payload = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/cancel",
                        ["params"] = new JsonObject { ["sessionId"] = SessionId }
                    };
                    await WriteLineAsync(payload.ToJsonString(), _cts.Token).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    _inFlightHandlers.TryRemove(hid, out _);
                    tcs.TrySetResult();
                }
            });

            return tcs.Task;
        }

        private async Task WriteLineAsync(string line, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
                await _process.StandardInput.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadStdoutAsync()
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync(_cts.Token) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{')) continue;
                    JsonDocument doc;
                    try
                    {
                        doc = JsonDocument.Parse(line);
                    }
                    catch (JsonException jex)
                    {
                        _log.Warn("AgyACP", $"Skipping malformed JSON line from agy acp: {jex.Message}");
                        continue;
                    }
                    using (doc)
                    {
                        Volatile.Read(ref _activePromptTimeout)?.Touch();
                        var root = doc.RootElement;
                        var hasMethod = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String;
                        var hasInboundId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String;
                        var hasNumericId = hasInboundId && idEl.ValueKind == JsonValueKind.Number;

                        if (hasMethod && hasInboundId)
                        {
                            var method = mEl.GetString() ?? string.Empty;
                            var clonedId = idEl.Clone();
                            if (method == "session/request_permission" && root.TryGetProperty("params", out var permParams))
                            {
                                var clonedParams = permParams.Clone();
                                TrackHandlerTask(() => HandlePermissionAsync(clonedId, clonedParams));
                            }
                            else
                            {
                                TrackHandlerTask(() => SendMethodNotFoundAsync(clonedId, method));
                            }
                        }
                        else if (hasMethod)
                        {
                            var method = mEl.GetString() ?? string.Empty;
                            if (method == "session/update" && root.TryGetProperty("params", out var updParams))
                            {
                                if (PlanChecklistHelper.TryParseAcpPlanUpdate(updParams, out var planSteps))
                                {
                                    if (!AcpUpdateGuard.ShouldIgnoreSessionUpdate(updParams, SessionId, "plan"))
                                    {
                                        OnPlanUpdated?.Invoke(planSteps);
                                    }
                                    continue;
                                }

                                var parsed = ParseSessionUpdate(updParams);
                                if (AcpUpdateGuard.ShouldIgnoreSessionUpdate(updParams, SessionId, parsed.Kind))
                                {
                                    continue;
                                }
                                if (parsed.Kind == "text" && !string.IsNullOrEmpty(parsed.Text)) OnTextDelta?.Invoke(parsed.Text);
                                else if (parsed.Kind == "thought" && !string.IsNullOrEmpty(parsed.Text)) OnReasoningDelta?.Invoke(parsed.Text);
                                else if (parsed.Kind == "tool")
                                {
                                    var (locPath, locLine) = ParseToolCallLocation(updParams);
                                    OnToolCallUpdate?.Invoke(parsed.ToolId, parsed.ToolTitle, parsed.ToolKind, parsed.ToolStatus, parsed.ToolDetails, parsed.ToolOutput, locPath, locLine);
                                }
                            }
                        }
                        else if (hasNumericId && idEl.TryGetInt64(out var respId) && _pending.TryRemove(respId, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                            {
                                var errMsg = ReadStr(errEl, "message");
                                var errCode = errEl.TryGetProperty("code", out var cEl) && cEl.TryGetInt32(out var codeVal) ? codeVal : 0;
                                if (errCode == -32000 || errMsg.Contains("Authentication required", StringComparison.OrdinalIgnoreCase))
                                {
                                    tcs.TrySetException(new AgyAuthenticationRequiredException(
                                        string.IsNullOrWhiteSpace(errMsg) ? "Authentication required for Antigravity CLI." : errMsg));
                                }
                                else
                                {
                                    tcs.TrySetException(new InvalidOperationException(string.IsNullOrWhiteSpace(errMsg) ? "Antigravity ACP error." : errMsg));
                                }
                            }
                            else if (root.TryGetProperty("result", out var resEl))
                            {
                                tcs.TrySetResult(resEl.Clone());
                            }
                            else
                            {
                                tcs.TrySetResult(null);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn("AgyACP", $"Stdout reader stopped: {ex.Message}");
            }
            finally
            {
                var stderrLines = _recentStderr.TakeLast(3).ToArray();
                var exitMessage = stderrLines.Length > 0
                    ? $"Antigravity CLI ACP process exited: {string.Join(" | ", stderrLines)}"
                    : "Antigravity CLI ACP process exited.";

                // Set _readerExitError sebelum drain _pending agar tidak terjadi missed-wakeup race
                _readerExitError = exitMessage;
                Thread.MemoryBarrier();

                foreach (var kv in _pending)
                {
                    if (_pending.TryRemove(kv.Key, out var tcs))
                    {
                        tcs.TrySetException(new InvalidOperationException(exitMessage));
                    }
                }
            }
        }

        private async Task ReadStderrAsync()
        {
            try
            {
                while (await _process.StandardError.ReadLineAsync(_cts.Token) is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        var redacted = _redactor.Redact(line);
                        _recentStderr.Enqueue(redacted);
                        while (_recentStderr.Count > 12)
                        {
                            _recentStderr.TryDequeue(out _);
                        }
                        _log.Warn("AgyCLI", redacted);
                    }
                }
            }
            catch { }
        }

        private async Task SendMethodNotFoundAsync(JsonElement rawId, string method)
        {
            var errResp = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(rawId.GetRawText()),
                ["error"] = new JsonObject
                {
                    ["code"] = -32601,
                    ["message"] = $"Method '{method}' is not implemented by KryonDesk client."
                }
            };
            await WriteLineAsync(errResp.ToJsonString(), _cts.Token);
        }

        private async Task HandlePermissionAsync(JsonElement rawId, JsonElement paramsEl)
        {
            var hasToolCall = paramsEl.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object;
            var toolTitle = hasToolCall ? ReadStr(tc, "title") : "Tool action";
            if (string.IsNullOrWhiteSpace(toolTitle)) toolTitle = "Tool action";
            var toolKind = hasToolCall ? ReadStr(tc, "kind") : string.Empty;
            var argsPreview = hasToolCall && tc.TryGetProperty("rawInput", out var ri) && ri.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? ri.GetRawText()
                : string.Empty;
            var options = paramsEl.TryGetProperty("options", out var opts) ? opts : default;

            string? chosen = null;
            var activeTimeout = Volatile.Read(ref _activePromptTimeout);
            activeTimeout?.PauseForApproval();
            try
            {
                if (PermissionHandler is not null)
                {
                    chosen = await PermissionHandler(toolTitle, toolKind, argsPreview, options, _cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                chosen = null;
            }
            catch (Exception ex)
            {
                _log.Warn("AgyACP", $"Permission handler failed for '{toolTitle}': {ex.Message}");
                chosen = null;
            }
            finally
            {
                activeTimeout?.ResumeAfterApproval();
            }

            var outcome = string.IsNullOrWhiteSpace(chosen)
                ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = chosen };

            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(rawId.GetRawText()),
                ["result"] = new JsonObject { ["outcome"] = outcome }
            };
            try
            {
                await WriteLineAsync(response.ToJsonString(), _cts.Token);
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            _cts.Cancel();
            try { _process.StandardInput.Close(); } catch { }
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            catch { }

            var waitTasks = new List<Task>();
            if (_stdoutTask is not null) waitTasks.Add(_stdoutTask);
            if (_stderrTask is not null) waitTasks.Add(_stderrTask);
            foreach (var t in _inFlightHandlers.Values) waitTasks.Add(t);
            if (waitTasks.Count > 0)
            {
                try { await Task.WhenAll(waitTasks).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { }
            }

            _process.Dispose();
            _writeLock.Dispose();
            _cts.Dispose();
        }
    }
}
