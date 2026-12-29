using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Copilot;

// Client ACP (Agent Client Protocol) JSON-RPC 2.0 NDJSON untuk GitHub Copilot CLI portable menggunakan PAT saja (tanpa login device)
public sealed class CopilotAcpClient
{
    public const string AutoModelId = "auto";
    public const string AutoModelDisplayName = "Auto";

    private const int AcpProtocolVersion = 1;

    public static bool IsAutoModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return true;
        }

        var normalized = modelId.Trim();
        return normalized.Equals(AutoModelId, StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("default", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("github-copilot-cli", StringComparison.OrdinalIgnoreCase);
    }

    public static ModelDescriptor CreateAutoModel(ProviderConfig provider)
    {
        var model = new ModelDescriptor
        {
            Id = AutoModelId,
            DisplayName = AutoModelDisplayName,
            ProviderId = provider.Id,
            ProviderName = provider.Name,
            ProviderKind = provider.Kind,
            ContextWindow = 200_000,
            SupportsTools = true,
            Badge = "Auto"
        };
        ModelEffortDetector.Apply(model);
        return model;
    }

    private readonly PortablePaths _paths;
    private readonly CopilotCliBinaryService _binaryService;
    private readonly SecretRedactor _redactor;
    private readonly AppLogService _log;

    public CopilotAcpClient(
        PortablePaths paths,
        CopilotCliBinaryService binaryService,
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
        string pat,
        string? workspaceDir = null,
        CancellationToken ct = default)
    {
        var binary = await _binaryService.DetectAsync(ct);
        if (!binary.IsInstalled)
        {
            throw new InvalidOperationException(binary.DiagnosticMessage);
        }

        if (string.IsNullOrWhiteSpace(pat))
        {
            throw new InvalidOperationException("GitHub PAT is required to query Copilot CLI models.");
        }

        _redactor.RegisterSecret(pat);

        var cwd = !string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir)
            ? workspaceDir
            : _paths.AppDirectory;

        await using var session = await StartSessionProcessAsync(binary.ExecutablePath, pat, null, ThinkingEffort.Standard, cwd, [], ct);
        var models = new List<ModelDescriptor> { CreateAutoModel(provider) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AutoModelId };

        foreach (var rawId in session.AvailableModels)
        {
            if (IsAutoModel(rawId)) continue;
            var trimmed = rawId.Trim();
            if (!seen.Add(trimmed)) continue;

            var m = new ModelDescriptor
            {
                Id = trimmed,
                DisplayName = FormatModelName(trimmed),
                ProviderId = provider.Id,
                ProviderName = provider.Name,
                ProviderKind = provider.Kind,
                ContextWindow = 200_000,
                SupportsTools = true,
                Badge = "Copilot CLI"
            };
            ModelEffortDetector.Apply(m);
            models.Add(m);
        }

        if (models.Count == 1)
        {
            _log.Warn("CopilotACP", "ACP session/new returned no explicit availableModels; keeping Auto (GitHub Copilot CLI) model.");
        }

        return models;
    }

    public static List<ModelDescriptor> GetDefaultCopilotModels(ProviderConfig provider)
        => [CreateAutoModel(provider)];

    public async Task<ChatMessage> RunTurnAsync(
        AgentRunContext ctx,
        string pat,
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

        // Copilot CLI selalu berjalan secara lokal sehingga tidak boleh dijalankan saat mode Host SSH aktif
        if (ctx.HostMode == HostMode.Ssh && ctx.SshHost is not null)
        {
            const string sshMsg = "GitHub Copilot CLI runs locally and does not support SSH remote host mode. Switch Host to Local or choose an API provider (OpenAI/Anthropic/Gemini/OpenRouter) for SSH workspaces.";
            assistantMsg.Content = $"> **SSH Not Supported for Copilot CLI:** {sshMsg}";
            assistantMsg.IsError = true;
            ctx.OnTextDelta?.Invoke(assistantMsg.Content);
            return assistantMsg;
        }

        var binary = await _binaryService.DetectAsync(ct);
        if (!binary.IsInstalled)
        {
            var msg = binary.DiagnosticMessage;
            assistantMsg.Content = $"> **Copilot CLI Required:** {msg}";
            ctx.OnTextDelta?.Invoke(assistantMsg.Content);
            return assistantMsg;
        }

        if (string.IsNullOrWhiteSpace(pat))
        {
            const string msg = "Configure a GitHub Fine-Grained PAT in Settings -> Providers & APIs.";
            assistantMsg.Content = $"> **Auth Required:** {msg}";
            ctx.OnTextDelta?.Invoke(assistantMsg.Content);
            return assistantMsg;
        }

        // Daftarkan PAT aktif ke redactor sejak awal turn agar tidak pernah bocor ke UI, log, atau penyimpanan
        _redactor.RegisterSecret(pat);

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

        await using var session = await StartSessionProcessAsync(
            binary.ExecutablePath,
            pat,
            ctx.ModelId,
            resolvedEffort,
            cwd,
            mcpPayload,
            ct);

        var hadToolSinceLastText = false;
        var subagentFilter = new AcpSubagentOutputFilter();
        // Selalu aktifkan filter <session_title> di semua turn ACP agar tag tidak pernah bocor meski muncul ulang di turn lanjutan
        var titleFilter = new SessionTitleTagFilter(
            ctx.RequestInlineSessionTitle ? (title => ctx.OnSessionTitleDetected?.Invoke(title)) : null);

        void EmitCleanDelta(string cleanText)
        {
            if (string.IsNullOrEmpty(cleanText)) return;
            var safeText = _redactor.Redact(cleanText);
            if (hadToolSinceLastText && contentBuilder.Length > 0 && !contentBuilder.ToString().EndsWith('\n'))
            {
                contentBuilder.Append("\n\n");
            }
            hadToolSinceLastText = false;
            contentBuilder.Append(safeText);
            ctx.OnTextDelta?.Invoke(safeText);
        }

        session.OnTextDelta = delta =>
        {
            var clean = subagentFilter.ProcessDelta(delta);
            clean = titleFilter.ProcessDelta(clean);
            EmitCleanDelta(clean);
        };
        session.OnReasoningDelta = delta =>
        {
            var safeDelta = _redactor.Redact(delta);
            reasoningBuilder.Append(safeDelta);
            ctx.OnReasoningDelta?.Invoke(safeDelta);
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

            var cleanSummary = _redactor.Redact(AgentActivityFormatter.CleanStepSummary(title, stepKind, mergedInput, targetPath));
            var safeTargetPath = _redactor.Redact(targetPath);
            var (formattedDetails, lineRange) = AgentActivityFormatter.FormatToolDetails(mergedInput, mergedOutput, stepKind, targetPath, locationLine);

            if (!stepMap.TryGetValue(id, out var step))
            {
                step = new AgentStepItem
                {
                    Id = id,
                    Kind = stepKind,
                    Summary = cleanSummary,
                    TargetPath = safeTargetPath,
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
                if (!string.IsNullOrWhiteSpace(safeTargetPath))
                {
                    step.TargetPath = safeTargetPath;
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
        session.PermissionHandler = async (toolTitle, argsPreview, optionsJson, token) =>
        {
            if (isChatOnly)
            {
                return SelectOptionId(optionsJson, ToolApprovalDecision.Deny);
            }

            // Kirim argsPreview apa adanya saat tersedia agar JSON argumen & Unicode escape terdekode utuh oleh PermissionPolicy
            var commandInput = string.IsNullOrWhiteSpace(argsPreview) ? toolTitle : argsPreview;
            var risk = PermissionPolicy.Classify("run_command", commandInput);
            // Blokir persetujuan sesi untuk perintah ShellSensitive agar selalu dikonfirmasi setiap kali dijalankan
            var canUseSessionApproval = PermissionPolicy.CanUseSessionApproval(risk);
            bool alreadyApproved;
            lock (ctx.SessionApprovedTools)
            {
                alreadyApproved = canUseSessionApproval && ctx.SessionApprovedTools.Contains(toolTitle);
            }
            var needsAsk = PermissionPolicy.RequiresApproval(ctx.PermissionMode, risk) && !alreadyApproved;

            var decision = ToolApprovalDecision.Approve;
            if (needsAsk && ctx.OnApprovalRequested is null)
            {
                // Fail closed: tanpa callback approval, permintaan ditolak.
                decision = ToolApprovalDecision.Deny;
            }
            else if (needsAsk)
            {
                decision = await ctx.OnApprovalRequested!(new ToolApprovalRequest
                {
                    ToolName = _redactor.Redact(toolTitle),
                    ArgumentsPreview = _redactor.Redact(argsPreview),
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
        finally
        {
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

        sw.Stop();
        assistantMsg.Content = _redactor.Redact(contentBuilder.ToString().Trim());
        assistantMsg.ReasoningContent = _redactor.Redact(reasoningBuilder.ToString().Trim());
        assistantMsg.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
        return assistantMsg;
    }

    internal static List<string> BuildServerArguments(string? modelId, ThinkingEffort effort)
    {
        var args = new List<string> { "--acp", "--stdio" };

        if (!IsAutoModel(modelId))
        {
            args.Add("--model");
            args.Add(modelId!.Trim());

            var effortArg = effort switch
            {
                ThinkingEffort.Low => "low",
                ThinkingEffort.Medium => "medium",
                ThinkingEffort.High => "high",
                ThinkingEffort.ExtraHigh or ThinkingEffort.Max => "xhigh",
                _ => null
            };
            if (effortArg is not null)
            {
                args.Add($"--effort={effortArg}");
            }
        }

        return args;
    }

    internal static List<string> ParseNewSessionModels(JsonElement? resultEl)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw.Trim()))
            {
                list.Add(raw.Trim());
            }
        }

        if (resultEl is not { ValueKind: JsonValueKind.Object } obj) return list;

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
                        if (string.IsNullOrWhiteSpace(modelId)) modelId = ReadStr(m, "name");
                        Add(modelId);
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
                            if (string.IsNullOrWhiteSpace(val)) val = ReadStr(opt, "name");
                            Add(val);
                        }
                        else if (opt.ValueKind == JsonValueKind.String)
                        {
                            Add(opt.GetString());
                        }
                    }
                }
            }
        }

        return list;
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

    private async Task<AcpProcessSession> StartSessionProcessAsync(
        string exePath,
        string pat,
        string? modelId,
        ThinkingEffort effort,
        string cwd,
        JsonArray mcpServers,
        CancellationToken ct)
    {
        _paths.EnsureDirectories();
        var args = BuildServerArguments(modelId, effort);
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
            psi.Arguments = AgyAcpClient.BuildCmdBatchArguments(exePath, args);
        }
        else
        {
            foreach (var a in args) psi.ArgumentList.Add(a);
        }

        // Hanya gunakan mode PAT (tanpa Device Flow login)
        psi.Environment["COPILOT_HOME"] = _paths.CopilotHomeDirectory;
        psi.Environment["COPILOT_AUTO_UPDATE"] = "false";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["GH_TOKEN"] = pat.Trim();
        psi.Environment["COPILOT_GITHUB_TOKEN"] = pat.Trim();
        psi.Environment.Remove("COPILOT_PROVIDER_TYPE");
        psi.Environment.Remove("COPILOT_PROVIDER_BASE_URL");
        psi.Environment.Remove("COPILOT_PROVIDER_API_KEY");
        psi.Environment.Remove("COPILOT_PROVIDER_WIRE_API");

        _log.Info("CopilotACP", $"Starting {Path.GetFileName(exePath)} {string.Join(' ', args)}");
        var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            throw new InvalidOperationException("Failed to start GitHub Copilot CLI ACP process.");
        }

        // Gunakan LF-only NDJSON agar konsisten dengan Copilot CLI ACP (seperti GCopilotUI)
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
            if (session.AvailableModels.Count == 0 && sessionResp is { ValueKind: JsonValueKind.Object } respObj)
            {
                var keys = string.Join(", ", respObj.EnumerateObject().Select(p => p.Name));
                _log.Warn("CopilotACP", $"session/new returned 0 models (top-level keys: {keys}).");
            }
            if (string.IsNullOrWhiteSpace(session.SessionId))
            {
                throw new InvalidOperationException("Copilot CLI ACP returned an empty sessionId.");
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
        if (initResp is not { ValueKind: JsonValueKind.Object } root)
        {
            return true;
        }

        if (root.TryGetProperty("agentCapabilities", out var caps) && caps.ValueKind == JsonValueKind.Object &&
            caps.TryGetProperty("promptCapabilities", out var promptCaps) && promptCaps.ValueKind == JsonValueKind.Object &&
            promptCaps.TryGetProperty("image", out var imgEl) &&
            (imgEl.ValueKind == JsonValueKind.True || imgEl.ValueKind == JsonValueKind.False))
        {
            return imgEl.GetBoolean();
        }

        // Default true jika server tidak secara eksplisit mengembalikan false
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
        if (!string.IsNullOrWhiteSpace(systemPromptOverride))
        {
            promptText = $"[Workspace Context & Instructions]\n{systemPromptOverride.Trim()}\n\n" + promptText;
        }
        if (isChatOnly)
        {
            promptText = "[Chat-only mode: answer conversationally without editing files or running shell commands.]\n\n" + promptText;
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
        var prevMessages = history.TakeWhile(m => m != lastUser).TakeLast(6).ToList();
        if (prevMessages.Count > 0)
        {
            sb.AppendLine("[Recent Conversation Context]");
            foreach (var m in prevMessages)
            {
                var snippet = m.Content.Length > 1200 ? m.Content[..1200] + "..." : m.Content;
                sb.AppendLine($"{m.Role}: {snippet}");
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
                log?.Info("CopilotACP", $"Routing {enabledCount} active custom MCP plugin(s) (Stdio & HTTP) through bridge '{AcpConnectorBridgeHelper.BridgeServerName}' with policy enforcement.");
            }
            return arr;
        }

        // Mode fallback tanpa bridge: hanya kirim Stdio yang tidak memiliki policy Off/Ask dan beri peringatan untuk plugin yang dilewati
        foreach (var p in plugins.Where(x => x.Enabled))
        {
            if (p.Transport == McpTransport.Http)
            {
                log?.Warn("CopilotACP", $"Skipping HTTP MCP plugin '{p.Name}' because ACP connector bridge is unavailable.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(p.Command))
            {
                continue;
            }

            if (HasRestrictedToolPolicies(p))
            {
                log?.Warn("CopilotACP", $"Skipping direct Stdio MCP plugin '{p.Name}' because ACP bridge is unavailable and the plugin has Off/Ask tool policies.");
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
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                var key = kv.Key.Trim();
                if (key.Equals("GH_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("COPILOT_GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                envArr.Add(new JsonObject
                {
                    ["name"] = key,
                    ["value"] = kv.Value ?? string.Empty
                });
            }

            // Kosongkan token GitHub di env proses MCP non-bridge agar PAT tidak bocor ke server MCP pihak ketiga
            envArr.Add(new JsonObject { ["name"] = "GH_TOKEN", ["value"] = string.Empty });
            envArr.Add(new JsonObject { ["name"] = "COPILOT_GITHUB_TOKEN", ["value"] = string.Empty });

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
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return result;
        }

        var current = new StringBuilder();
        char activeQuote = '\0';
        var hasToken = false;

        for (var i = 0; i < rawArgs.Length; i++)
        {
            var ch = rawArgs[i];

            if (activeQuote != '\0')
            {
                if (ch == '\\' && i + 1 < rawArgs.Length && (rawArgs[i + 1] == activeQuote || rawArgs[i + 1] == '\\'))
                {
                    current.Append(rawArgs[++i]);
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

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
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
                // Gunakan exact match agar fallback "allow" tidak mencocokkan "allow_always"
                if (!string.IsNullOrWhiteSpace(id) && kind.Equals(k, StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }
        }
        return null;
    }

    private static string FormatModelName(string id)
        => id.Replace('-', ' ').Replace('_', ' ');

    private static AgentStepKind MapToolKind(string kind, string title)
        => AgentActivityFormatter.ClassifyAcpToolKind(kind, title);

    private static AgentStepStatus MapToolStatus(string status) => status.ToLowerInvariant() switch
    {
        "completed" or "done" or "succeeded" => AgentStepStatus.Completed,
        "failed" or "error" => AgentStepStatus.Failed,
        "denied" or "cancelled" => AgentStepStatus.Denied,
        _ => AgentStepStatus.Running
    };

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
        private readonly ConcurrentDictionary<int, Task> _inFlightHandlers = new();
        private readonly ConcurrentQueue<string> _recentStderr = new();
        private readonly CancellationTokenSource _cts = new();
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private long _nextId;
        private int _handlerSeq;
        private volatile string? _readerExitError;
        private AcpActivityTimeout? _activePromptTimeout;

        public string SessionId { get; set; } = string.Empty;
        public List<string> AvailableModels { get; set; } = [];
        public bool SupportsImagePrompt { get; set; } = true;
        public Action<string>? OnTextDelta { get; set; }
        public Action<string>? OnReasoningDelta { get; set; }
        public Action<string, string, string, string, string, string, string, int?>? OnToolCallUpdate { get; set; }
        public Action<List<PlanStepItem>>? OnPlanUpdated { get; set; }
        public Func<string, string, JsonElement, CancellationToken, Task<string?>>? PermissionHandler { get; set; }

        public AcpProcessSession(Process process, SecretRedactor redactor, AppLogService log)
        {
            _process = process;
            _redactor = redactor;
            _log = log;
        }

        public void StartReaders()
        {
            _stdoutTask = Task.Run(ReadStdoutAsync);
            _stderrTask = Task.Run(ReadStderrAsync);
        }

        private void TrackHandlerTask(Func<Task> work)
        {
            var seq = Interlocked.Increment(ref _handlerSeq);
            Task? task = null;
            task = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _log.Warn("CopilotACP", $"Inbound request handler failed: {ex.Message}");
                }
                finally
                {
                    _inFlightHandlers.TryRemove(seq, out _);
                }
            });
            _inFlightHandlers[seq] = task;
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
                $"Copilot ACP request '{method}'",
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

            // Cek ulang _readerExitError sesudah registrasi _pending untuk menutup missed-wakeup race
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
                    tcs.TrySetException(new TimeoutException($"Copilot ACP request '{method}' timed out after {timeout.TotalSeconds:0.#}s.")));

                return await tcs.Task;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public async Task CancelAsync()
        {
            if (string.IsNullOrWhiteSpace(SessionId)) return;
            try
            {
                var payload = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/cancel",
                    ["params"] = new JsonObject { ["sessionId"] = SessionId }
                };
                await WriteLineAsync(payload.ToJsonString(), CancellationToken.None);
            }
            catch { }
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
                        _log.Warn("CopilotACP", $"Skipping malformed JSON line from copilot acp: {jex.Message}");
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
                                var errMsg = _redactor.Redact(ReadStr(errEl, "message"));
                                tcs.TrySetException(new InvalidOperationException(string.IsNullOrWhiteSpace(errMsg) ? "Copilot ACP error." : errMsg));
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
                _log.Warn("CopilotACP", $"Stdout reader stopped: {ex.Message}");
            }
            finally
            {
                var stderrLines = _recentStderr.TakeLast(3).ToArray();
                var exitMessage = _redactor.Redact(stderrLines.Length > 0
                    ? $"Copilot CLI ACP process exited: {string.Join(" | ", stderrLines)}"
                    : "Copilot CLI ACP process exited.");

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
                        _log.Warn("CopilotCLI", redacted);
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
            try
            {
                await WriteLineAsync(errResp.ToJsonString(), _cts.Token);
            }
            catch { }
        }

        private async Task HandlePermissionAsync(JsonElement rawId, JsonElement paramsEl)
        {
            var hasToolCall = paramsEl.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object;
            var toolTitle = hasToolCall ? ReadStr(tc, "title") : "Tool action";
            if (string.IsNullOrWhiteSpace(toolTitle)) toolTitle = "Tool action";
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
                    chosen = await PermissionHandler(toolTitle, argsPreview, options, _cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                chosen = null;
            }
            catch (Exception ex)
            {
                _log.Warn("CopilotACP", $"Permission handler failed for '{toolTitle}': {ex.Message}");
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
