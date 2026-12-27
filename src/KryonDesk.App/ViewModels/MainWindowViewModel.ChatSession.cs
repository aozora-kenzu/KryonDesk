using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Agy;
using KryonDesk.Core.Connectors;
using KryonDesk.Core.Copilot;
using KryonDesk.Core.Git;
using KryonDesk.Core.Mcp;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using KryonDesk.Core.Storage;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // ==================== Chat Send / Streaming / Approval ====================

    [RelayCommand]
    private void UseStarterPrompt(string prompt)
    {
        if (prompt == "SETTINGS")
        {
            OpenSettings("Providers");
            return;
        }
        PromptText = prompt;
        FireAndForget(SendMessageAsync(), nameof(SendMessageAsync));
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        var input = PromptText.Trim();
        if (string.IsNullOrEmpty(input) && Attachments.Count == 0) return;

        if (IsGenerating) return;

        // Tangani slash commands lokal
        if (input.StartsWith('/'))
        {
            if (await HandleSlashCommandAsync(input))
            {
                PromptText = string.Empty;
                IsAutocompleteOpen = false;
                return;
            }
            // Refresh input bila slash command (mis. /review atau /<skill>) memperluas PromptText
            input = PromptText.Trim();
        }

        if (SelectedProvider is null || SelectedModel is null)
        {
            ShowToast("Please configure an account or AI provider in Settings.", "warn");
            OpenSettings("Accounts");
            return;
        }

        if (!ConversationProviderResolver.IsValidActivePair(SelectedProvider, SelectedModel, _providers))
        {
            RefreshAvailableModels();
            ShowToast("Selected provider is disabled or mismatched with the selected model. Please pick an active model.", "warn");
            return;
        }

        if (SelectedProvider.Kind == ProviderKind.AntigravityCli)
        {
            var activeAgy = _accounts.GetActiveAgyAccount();
            if (activeAgy is null)
            {
                ShowToast("Add and sign in to an Antigravity CLI account in Settings -> Accounts first.", "warn");
                OpenSettings("Accounts");
                return;
            }
            if (!activeAgy.IsAuthenticated)
            {
                ShowToast($"Sign in to Antigravity account '{activeAgy.DisplayTitle}' in Settings -> Accounts first.", "warn");
                OpenSettings("Accounts");
                return;
            }
        }
        else if (SelectedProvider.Kind == ProviderKind.GitHubModels)
        {
            var activeCopilot = _accounts.GetActiveCopilotAccount();
            if (activeCopilot is null || !activeCopilot.HasPat)
            {
                ShowToast("Configure a Fine-Grained PAT for the active GitHub Copilot account in Settings -> Accounts first.", "warn");
                OpenSettings("Accounts");
                return;
            }
        }
        else if (SelectedProvider.Kind != ProviderKind.CustomOpenAi && !SelectedProvider.HasApiKey)
        {
            ShowToast($"Add an API key for {SelectedProvider.Name} in Settings -> API Providers first.", "warn");
            OpenSettings("Providers");
            return;
        }

        var userMsg = new ChatMessage
        {
            Role = "user",
            Content = input,
            Attachments = [.. Attachments.Select(a => a.Model)],
            Timestamp = DateTimeOffset.UtcNow
        };
        ClearAttachmentsAndDispose();

        PromptText = string.Empty;
        IsAutocompleteOpen = false;

        var targetConversation = _activeConversation;
        _deletedConversationIds.Remove(targetConversation.Id);
        var targetApprovedTools = _sessionApprovedTools;
        var targetProvider = SelectedProvider;
        var targetModel = SelectedModel;
        var isFirstTurn = targetConversation.Messages.Count == 0;
        var firstAttachmentLabel = userMsg.Attachments.FirstOrDefault()?.Label;
        var shouldAutoTitle = isFirstTurn && AutoGenerateTitles && !targetConversation.HasCustomTitle;
        var useInlineCliTitle = shouldAutoTitle && targetProvider.IsAccountBased;
        var receivedAiTitle = false;

        if (isFirstTurn)
        {
            if (AutoGenerateTitles && !targetConversation.HasCustomTitle)
            {
                targetConversation.Title = ConversationTitleService.BuildSmartFallbackTitle(
                    input,
                    fallbackAttachmentLabel: firstAttachmentLabel);
            }
            else if (!targetConversation.HasCustomTitle)
            {
                var titleSource = !string.IsNullOrWhiteSpace(input)
                    ? input
                    : firstAttachmentLabel ?? "New Conversation";
                targetConversation.Title = titleSource.Length > 42 ? titleSource[..42] + "..." : titleSource;
            }
            if (!_conversations.Any(c => c.Id == targetConversation.Id))
            {
                _conversations.Insert(0, targetConversation);
            }
            RebuildSidebarCollections();
        }

        // Rampingkan jendela UI bila user sebelumnya sempat memuat banyak pesan lama lalu mengirim prompt baru
        TrimMessageWindowIfNeeded(isAutoScrollPinned: true, forceToTarget: true);

        targetConversation.Messages.Add(userMsg);
        Messages.Add(new ChatMessageViewModel(userMsg, _store.Paths.DataDirectory));
        RefreshTurnNavDots(userMsg.Id);
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));

        var assistantPlaceholder = new ChatMessage
        {
            Role = "assistant",
            ModelDisplay = targetModel.DisplayName,
            ProviderName = targetProvider.Name,
            Timestamp = DateTimeOffset.UtcNow
        };
        var assistantVm = new ChatMessageViewModel(assistantPlaceholder, _store.Paths.DataDirectory)
        {
            IsStreaming = true,
            IsTimelineExpanded = false
        };
        Messages.Add(assistantVm);
        ScrollToBottomRequested?.Invoke(true);

        IsGenerating = true;
        _generatingConversationId = targetConversation.Id;
        using var turnCts = new CancellationTokenSource();
        _generationCts = turnCts;

        Stopwatch? liveSw = null;
        DispatcherTimer? liveTimer = null;
        DispatcherTimer? streamPacerTimer = null;

        var workspaceRoot = ResolveActiveConversationWorkspaceRoot() ?? string.Empty;
        var deltaBuffer = new StreamingDeltaBuffer();

        void ApplyChunksOnUi(IReadOnlyList<(bool IsReasoning, string Delta)> chunks)
        {
            if (chunks.Count == 0) return;

            foreach (var (isReasoning, chunkText) in chunks)
            {
                if (isReasoning)
                {
                    assistantVm.AppendStreamingReasoning(chunkText);
                }
                else
                {
                    assistantVm.AppendStreamingText(chunkText);
                }
            }

            if (ReferenceEquals(_activeConversation, targetConversation))
            {
                ScrollToBottomRequested?.Invoke(false);
            }
        }

        void DrainSmoothFrameOnUi()
        {
            if (!deltaBuffer.HasPending) return;
            var chunks = ReducedMotion
                ? deltaBuffer.TakeAdaptiveFrame()
                : deltaBuffer.TakeSmoothFrame();
            ApplyChunksOnUi(chunks);
        }

        void FlushBufferedDeltasOnUi() => ApplyChunksOnUi(deltaBuffer.Drain());

        try
        {
            // Mulai stopwatch dan timer di dalam try agar pasti dihentikan bersih di finally meski inisialisasi gagal
            liveSw = Stopwatch.StartNew();
            liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            liveTimer.Tick += (_, _) =>
            {
                if (assistantVm.IsStreaming && liveSw is not null)
                {
                    assistantVm.TickStreamingDuration(liveSw.Elapsed.TotalSeconds);
                }
            };
            liveTimer.Start();

            // Pacer adaptif 60 FPS agar token streaming yang tiba terputus-putus tetap mengalir halus
            streamPacerTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(16),
                DispatcherPriority.Render,
                (_, _) => DrainSmoothFrameOnUi());
            streamPacerTimer.Start();
            var runCtx = new AgentRunContext
            {
                Provider = targetProvider,
                ModelId = targetModel.Id,
                ModelDescriptor = targetModel,
                ThinkingEffort = SelectedThinkingEffort,
                WorkspaceMode = SelectedWorkspaceMode,
                History = [.. targetConversation.Messages],
                ProjectId = targetConversation.ProjectId ?? SelectedProject?.Id,
                ProjectName = SelectedProject?.Name,
                WorkspaceRoot = workspaceRoot,
                DataDirectory = _store.Paths.DataDirectory,
                HostMode = SelectedHostMode,
                SshHost = SelectedSshHost,
                PermissionMode = SelectedPermissionMode,
                EnabledPlugins = [.. _plugins.Where(p => p.Enabled)],
                EnabledConnectors = GetActiveConnectorsSnapshot(),
                SystemPromptOverride = SystemPromptOverride,
                ProjectContextPrompt = ProjectContextService.BuildCombinedContextPrompt(
                    workspaceRoot,
                    _store.Paths.MemoryDirectory,
                    SelectedProject?.Id,
                    SelectedProject?.Name),
                MaxSteps = MaxAgentSteps,
                RequestInlineSessionTitle = useInlineCliTitle,
                SessionApprovedTools = targetApprovedTools,
                OnTextDelta = delta => deltaBuffer.AppendText(delta),
                OnReasoningDelta = delta => deltaBuffer.AppendReasoning(delta),
                OnSessionTitleDetected = detectedTitle =>
                {
                    receivedAiTitle = true;
                    Dispatcher.UIThread.Post(() => ApplyAutoGeneratedTitle(targetConversation, detectedTitle, saveConversation: true));
                },
                OnStepUpdated = step => Dispatcher.UIThread.Post(() =>
                {
                    FlushBufferedDeltasOnUi();
                    assistantVm.UpsertStreamingStep(step);
                    if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                }),
                OnPlanUpdated = steps => Dispatcher.UIThread.Post(() =>
                {
                    assistantVm.UpdatePlanSteps(steps);
                    if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                }),
                OnDiffRecorded = diff => Dispatcher.UIThread.Post(() =>
                {
                    FlushBufferedDeltasOnUi();
                    assistantVm.UpsertFileDiff(diff);
                    if (ReferenceEquals(_activeConversation, targetConversation))
                    {
                        UpsertSessionDiff(diff);
                        SelectedDiffFile = diff;
                        ScrollToBottomRequested?.Invoke(false);
                    }
                    assistantVm.RefreshComputed();
                }),
                OnApprovalRequested = (req, ct) => RequestUserApprovalAsync(req, ct, turnCts.Token)
            };

            var completed = await _orchestrator.RunTurnAsync(runCtx, turnCts.Token);
            assistantPlaceholder.Content = completed.Content;
            assistantPlaceholder.ReasoningContent = completed.ReasoningContent;
            assistantPlaceholder.Steps = completed.Steps;
            if (completed.PlanSteps.Count > 0)
            {
                assistantPlaceholder.PlanSteps = completed.PlanSteps;
            }
            assistantPlaceholder.FileDiffs = completed.FileDiffs;
            assistantPlaceholder.DurationSeconds = completed.DurationSeconds;
            assistantPlaceholder.Usage = completed.Usage;

            if (shouldAutoTitle && !receivedAiTitle && !completed.IsError && !targetConversation.HasCustomTitle)
            {
                if (!targetProvider.IsAccountBased)
                {
                    FireAndForget(GenerateByokTitleInBackgroundAsync(
                        targetConversation,
                        targetProvider,
                        targetModel.Id,
                        input,
                        completed.Content,
                        firstAttachmentLabel), nameof(GenerateByokTitleInBackgroundAsync));
                }
                else if (string.IsNullOrWhiteSpace(input))
                {
                    var refined = ConversationTitleService.BuildSmartFallbackTitle(
                        input,
                        completed.Content,
                        firstAttachmentLabel);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        ApplyAutoGeneratedTitle(targetConversation, refined, saveConversation: false));
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                streamPacerTimer?.Stop();
                FlushBufferedDeltasOnUi();
                assistantVm.DurationSeconds = completed.DurationSeconds;
                assistantVm.FinishStreaming(assistantPlaceholder);
                if (completed.Usage is not null && completed.Usage.TotalTokens > 0)
                {
                    assistantVm.UsageText = $"{completed.Usage.TotalTokens:N0} tok" +
                                            (completed.Usage.EstimatedCostUsd > 0 ? $" · {Services.AppCurrencyManager.Format(completed.Usage.EstimatedCostUsd)}" : string.Empty);
                }
                assistantVm.RefreshComputed();
                if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
            });

            var summary = string.IsNullOrWhiteSpace(completed.Content)
                ? $"Completed in {completed.DurationSeconds:0.#}s."
                : completed.Content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Task completed.";
            DesktopNotificationRequested?.Invoke(
                $"Agent Finished ({targetModel.DisplayName})",
                summary,
                DesktopNotificationKind.AgentCompleted,
                false);
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                streamPacerTimer?.Stop();
                FlushBufferedDeltasOnUi();
                assistantVm.DurationSeconds = Math.Round(Math.Max(0.1, liveSw?.Elapsed.TotalSeconds ?? 0), 1);
                if (string.IsNullOrWhiteSpace(assistantVm.Content))
                {
                    assistantVm.AppendStreamingText("_Generation cancelled._");
                }
                assistantVm.FinishStreaming(assistantPlaceholder, AgentStepStatus.Denied);
                if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
            });
        }
        catch (Exception ex)
        {
            _log.Error("Chat", "Turn execution failed", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                streamPacerTimer?.Stop();
                FlushBufferedDeltasOnUi();
                assistantVm.DurationSeconds = Math.Round(Math.Max(0.1, liveSw?.Elapsed.TotalSeconds ?? 0), 1);
                assistantVm.AppendStreamingText($"\n\n> **Error:** {ex.Message}");
                assistantVm.FinishStreaming(assistantPlaceholder, AgentStepStatus.Failed);
                if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                ShowToast($"Error: {ex.Message}", "error");
            });
        }
        finally
        {
            streamPacerTimer?.Stop();
            liveTimer?.Stop();
            liveSw?.Stop();
            if (ReferenceEquals(_generationCts, turnCts))
            {
                _generationCts = null;
                _generatingConversationId = null;
                IsGenerating = false;
                PendingApproval = null;
            }
            // Jangan menghidupkan kembali percakapan yang sudah dihapus user saat turn masih berjalan
            var conversationStillExists = !_deletedConversationIds.Contains(targetConversation.Id)
                                          && _conversations.Any(c => c.Id == targetConversation.Id);
            if (conversationStillExists)
            {
                // Simpan selalu ke percakapan asal turn ini agar respons lama tidak bocor ke percakapan baru
                targetConversation.Messages.Add(assistantPlaceholder);
                _store.SaveConversation(targetConversation);
            }
            RebuildSidebarCollections();
            if (ReferenceEquals(_activeConversation, targetConversation))
            {
                RefreshTurnNavDots();
                UpdateContextRing();
                TurnCompletedTrimRequested?.Invoke();
            }
            RefreshUsageSummary();
            if (targetProvider.Kind == ProviderKind.GitHubModels)
            {
                FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
            }
            else if (targetProvider.Kind == ProviderKind.AntigravityCli)
            {
                FireAndForget(RefreshAgyQuotaAsync(force: true), nameof(RefreshAgyQuotaAsync));
            }
        }
    }

    private void ApplyAutoGeneratedTitle(ConversationRecord conversation, string? candidateTitle, bool saveConversation)
    {
        if (conversation.HasCustomTitle) return;
        if (_deletedConversationIds.Contains(conversation.Id) ||
            !_conversations.Any(c => c.Id == conversation.Id))
        {
            return;
        }
        var clean = ConversationTitleService.SanitizeTitle(candidateTitle);
        if (string.IsNullOrWhiteSpace(clean) ||
            string.Equals(conversation.Title, clean, StringComparison.Ordinal))
        {
            return;
        }

        conversation.Title = clean;
        if (saveConversation)
        {
            _store.SaveConversation(conversation, touchTimestamp: false);
        }

        var updatedAnySidebarItem = false;
        foreach (var item in UnassignedConversations)
        {
            if (item.Id == conversation.Id)
            {
                item.Refresh();
                updatedAnySidebarItem = true;
            }
        }
        foreach (var group in ProjectGroups)
        {
            foreach (var item in group.Conversations)
            {
                if (item.Id == conversation.Id)
                {
                    item.Refresh();
                    updatedAnySidebarItem = true;
                }
            }
        }
        foreach (var item in SearchResults)
        {
            if (item.Id == conversation.Id)
            {
                item.Refresh();
            }
        }

        if (!updatedAnySidebarItem)
        {
            RebuildSidebarCollections();
        }

        if (ReferenceEquals(_activeConversation, conversation))
        {
            OnPropertyChanged(nameof(BreadcrumbText));
            OnPropertyChanged(nameof(HasBreadcrumb));
        }
    }

    private async Task GenerateByokTitleInBackgroundAsync(
        ConversationRecord conversation,
        ProviderConfig provider,
        string modelId,
        string userPrompt,
        string assistantReply,
        string? firstAttachmentLabel)
    {
        try
        {
            var generated = await ConversationTitleService.GenerateTitleWithProviderAsync(
                _router,
                provider,
                modelId,
                userPrompt,
                assistantReply,
                CancellationToken.None);

            var finalTitle = !string.IsNullOrWhiteSpace(generated)
                ? generated
                : ConversationTitleService.BuildSmartFallbackTitle(userPrompt, assistantReply, firstAttachmentLabel);

            if (!string.IsNullOrWhiteSpace(finalTitle))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                    ApplyAutoGeneratedTitle(conversation, finalTitle, saveConversation: true));
            }
        }
        catch
        {
            // Pembuatan judul background tidak boleh mengganggu alur chat utama
        }
    }

    private void DetachActiveGenerationForConversationSwitch()
    {
        if (!IsGenerating && _generationCts is null) return;
        StopGeneration();
        _generationCts = null;
        _generatingConversationId = null;
        IsGenerating = false;
        PendingApproval = null;
    }

    [RelayCommand]
    private void StopGeneration()
    {
        var cts = _generationCts;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }

        var pending = PendingApproval;
        if (pending is not null)
        {
            pending.Tcs.TrySetResult(ToolApprovalDecision.Deny);
            if (ReferenceEquals(PendingApproval, pending))
            {
                PendingApproval = null;
            }
        }
    }

    private async Task<ToolApprovalDecision> RequestUserApprovalAsync(
        ToolApprovalRequest req,
        CancellationToken callerCt,
        CancellationToken turnCt)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, turnCt);
        var token = linkedCts.Token;

        // Serialisasi permintaan approval agar concurrent tool calls tidak saling menimpa slot UI
        await _approvalGate.WaitAsync(token).ConfigureAwait(false);
        var vm = new PendingApprovalViewModel
        {
            ToolName = req.ToolName,
            ArgumentsPreview = req.ArgumentsPreview,
            RiskLabel = req.RiskLevel.ToString()
        };

        try
        {
            token.ThrowIfCancellationRequested();

            // Daftarkan pembatalan sebelum dispatch ke UI agar race StopGeneration() tidak pernah membuat Tcs menggantung
            using var cancelReg = token.Register(() => vm.Tcs.TrySetCanceled(token));

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    PendingApproval = vm;
                    ScrollToBottomRequested?.Invoke(false);
                }
            });

            if (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            DesktopNotificationRequested?.Invoke(
                "Approval Required",
                $"{req.ToolName} requires your review.",
                DesktopNotificationKind.ApprovalRequired,
                false);

            return await vm.Tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(PendingApproval, vm))
                {
                    PendingApproval = null;
                }
            });
            try { _approvalGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    [RelayCommand]
    private void ApproveTool() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.Approve);

    [RelayCommand]
    private void ApproveToolSession() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.ApproveSession);

    [RelayCommand]
    private void DenyTool() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.Deny);

    private async Task<bool> HandleSlashCommandAsync(string cmd)
    {
        var trimmed = cmd.TrimStart();
        if (!trimmed.StartsWith('/')) return false;

        // Pisahkan token command berdasarkan whitespace apa pun (termasuk \r, \n, \t)
        var cmdEnd = 0;
        while (cmdEnd < trimmed.Length && !char.IsWhiteSpace(trimmed[cmdEnd]))
        {
            cmdEnd++;
        }
        var firstToken = trimmed[..cmdEnd];
        var remainder = cmdEnd < trimmed.Length ? trimmed[cmdEnd..].Trim() : string.Empty;
        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var lower = firstToken.ToLowerInvariant();
        switch (lower)
        {
            case "/compact":
            {
                var keepCount = parts.Length >= 2 && int.TryParse(parts[1], out var k) && k >= 2 ? Math.Min(k, 20) : 6;
                var outcome = ProjectContextService.CompactConversation(_activeConversation.Messages, keepCount);
                if (!outcome.Compacted)
                {
                    ShowToast($"Conversation is already concise ({outcome.OriginalMessageCount} messages).", "info");
                    return true;
                }
                _store.SaveConversation(_activeConversation);
                PopulateWindowedMessages(_activeConversation);
                SelectedDiffFile = SessionDiffFiles.LastOrDefault();
                OnPropertyChanged(nameof(HasSessionDiffs));
                UpdateContextRing();
                ScrollToBottomRequested?.Invoke(true);
                var saved = Math.Max(0, outcome.EstimatedTokensBefore - outcome.EstimatedTokensAfter);
                ShowToast($"Compacted {outcome.OriginalMessageCount} -> {outcome.NewMessageCount} messages (~{saved:N0} tokens saved).", "success");
                return true;
            }
            case "/remember":
            {
                var note = remainder;
                if (string.IsNullOrWhiteSpace(note))
                {
                    ShowToast("Usage: /remember <fact or project decision to save>", "warn");
                    return true;
                }
                var savedPath = ProjectContextService.AppendProjectMemory(
                    _store.Paths.MemoryDirectory,
                    SelectedProject?.Id,
                    SelectedProject?.Name,
                    note);
                ShowToast($"Saved to project memory ({Path.GetFileName(savedPath)}).", "success");
                return true;
            }
            case "/memory":
            {
                if (parts.Length >= 2 && parts[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    ProjectContextService.ClearProjectMemory(_store.Paths.MemoryDirectory, SelectedProject?.Id, SelectedProject?.Name);
                    ShowToast("Cleared persistent memory for this project.", "info");
                    return true;
                }
                var mem = ProjectContextService.LoadProjectMemory(_store.Paths.MemoryDirectory, SelectedProject?.Id, SelectedProject?.Name);
                var filePath = ProjectContextService.GetMemoryFilePath(_store.Paths.MemoryDirectory, SelectedProject?.Id, SelectedProject?.Name);
                if (string.IsNullOrWhiteSpace(mem))
                {
                    ShowToast($"Project memory is empty. Use '/remember <note>' to save facts to {Path.GetFileName(filePath)}.", "info");
                }
                else
                {
                    var preview = mem.Length > 220 ? mem[..220] + "..." : mem;
                    ShowToast($"Memory ({Path.GetFileName(filePath)}): {preview}", "info");
                }
                return true;
            }
            case "/rules":
            {
                var rules = ProjectContextService.LoadProjectRules(SelectedProject?.LocalPath);
                var skills = ProjectContextService.LoadSkills(_store.Paths.SkillsDirectory, SelectedProject?.LocalPath);
                var ruleLabel = rules is not null ? Path.GetFileName(rules.SourcePath) : "None";
                var skillLabel = skills.Count > 0 ? string.Join(", ", skills.Select(s => "/" + s.Name)) : "None (put .md files in data/skills/)";
                ShowToast($"Rules: {ruleLabel} · Skills ({skills.Count}): {skillLabel}", "info");
                return true;
            }
            case "/rewind":
            case "/undo":
                var stepsBack = parts.Length >= 2 && int.TryParse(parts[1], out var n) && n > 0 ? n : 1;
                OpenRewindModalCore(targetMessage: null, stepsBackFromLatest: stepsBack);
                return true;
            case "/clear":
                NewConversation();
                return true;
            case "/diff":
                RightPanelTab = "Diff";
                IsRightPanelVisible = true;
                return true;
            case "/git":
                await AttachGitDiffAsync();
                return true;
            case "/workbench":
                RightPanelTab = "Git";
                IsRightPanelVisible = true;
                return true;
            case "/terminal":
                RightPanelTab = "Terminal";
                IsRightPanelVisible = true;
                return true;
            case "/swarm":
                ActiveView = "Swarm";
                return true;
            case "/usage":
                OpenSettings("Usage");
                return true;
            case "/export":
            {
                var fmt = parts.Length >= 2 &&
                          (parts[1].Equals("html", StringComparison.OrdinalIgnoreCase) ||
                           parts[1].Equals("htm", StringComparison.OrdinalIgnoreCase))
                    ? "html"
                    : "md";
                ExportConversationRequested?.Invoke(_activeConversation, fmt);
                return true;
            }
            case "/settings":
                OpenSettings("Accounts");
                return true;
            case "/review":
                PromptText = "Review the current project changes and code for bugs, security risks, and maintainability issues.";
                return false;
            case "/help":
                ShowToast("Commands: /compact /remember /memory /rules /rewind /undo /clear /diff /git /swarm /export /usage /settings /review /help", "info");
                return true;
            default:
            {
                // Cek apakah slash command cocok dengan Portable Skill di data/skills/ atau .kryondesk/skills/
                var slug = lower.TrimStart('/');
                var skills = ProjectContextService.LoadSkills(_store.Paths.SkillsDirectory, SelectedProject?.LocalPath);
                var skill = skills.FirstOrDefault(s => s.Name.Equals(slug, StringComparison.OrdinalIgnoreCase));
                if (skill is not null)
                {
                    PromptText = ProjectContextService.ExpandSkillPrompt(skill, remainder);
                    return false;
                }
                return false;
            }
        }
    }

    [RelayCommand]
    private void OpenDiffReview(ChatMessageViewModel? msg = null)
    {
        if (msg is not null && msg.FileDiffs.Count > 0)
        {
            var latest = msg.FileDiffs.Last();
            UpsertSessionDiff(latest);
            SelectedDiffFile = latest;
        }
        RightPanelTab = "Diff";
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void ToggleDiffList(ChatMessageViewModel msg)
        => msg.IsDiffListExpanded = !msg.IsDiffListExpanded;

    [RelayCommand]
    private void OpenDiffFile(FileDiffItemViewModel? item)
    {
        if (item is null) return;
        UpsertSessionDiff(item.Record);
        SelectedDiffFile = item.Record;
        RightPanelTab = "Diff";
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private async Task RevertSelectedDiffAsync()
    {
        if (SelectedDiffFile is null) return;
        var workspaceDir = ResolveActiveConversationWorkspaceRoot();
        if (string.IsNullOrWhiteSpace(workspaceDir))
        {
            ShowToast("Workspace folder is unavailable for reverting this file.", "warn");
            return;
        }

        try
        {
            var res = ConversationRewindHelper.RevertSingleDiff(SelectedDiffFile, workspaceDir);
            if (res.SkippedBinary && GitService.IsGitRepository(workspaceDir))
            {
                var (ok, msg) = await _git.RevertFileAsync(workspaceDir, SelectedDiffFile.RelativePath);
                if (ok)
                {
                    var full = Path.GetFullPath(Path.Combine(workspaceDir, SelectedDiffFile.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    SyncWorkspaceViewsAfterFileRollback([full], []);
                }
                ShowToast(msg, ok ? "success" : "error");
                return;
            }

            if (res.Success)
            {
                SyncWorkspaceViewsAfterFileRollback(
                    res.RestoredFile ? [res.ResolvedFullPath] : [],
                    res.DeletedFile ? [res.ResolvedFullPath] : []);
                ShowToast(res.Message, "success");
            }
            else
            {
                ShowToast($"Revert failed: {res.Message}", "error");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Revert file failed", ex);
            ShowToast($"Revert failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void ToggleTimeline(ChatMessageViewModel msg)
        => msg.IsTimelineExpanded = !msg.IsTimelineExpanded;

    [RelayCommand]
    private void ToggleReasoning(ChatMessageViewModel msg)
        => msg.IsReasoningExpanded = !msg.IsReasoningExpanded;

    [RelayCommand]
    private void ToggleStepDetails(AgentStepViewModel step)
        => step.IsExpanded = !step.IsExpanded;

    [RelayCommand]
    private void SetMessageFeedback(object? parameter)
    {
        if (parameter is string str)
        {
            var parts = str.Split('|');
            if (parts.Length == 2 && Enum.TryParse<MessageFeedback>(parts[1], out var fb))
            {
                var target = Messages.FirstOrDefault(m => m.Model.Id == parts[0]);
                if (target is not null)
                {
                    target.Feedback = target.Feedback == fb ? MessageFeedback.None : fb;
                    target.Model.Feedback = target.Feedback;
                    _store.SaveConversation(_activeConversation);
                }
            }
        }
    }

    private static ChatMessage CloneMessage(ChatMessage source)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(source);
        return System.Text.Json.JsonSerializer.Deserialize<ChatMessage>(json) ?? new ChatMessage
        {
            Role = source.Role,
            Content = source.Content,
            ReasoningContent = source.ReasoningContent,
            ModelDisplay = source.ModelDisplay,
            ProviderName = source.ProviderName,
            DurationSeconds = source.DurationSeconds,
            Timestamp = source.Timestamp,
            Feedback = source.Feedback,
            IsError = source.IsError
        };
    }

    [RelayCommand]
    private void ForkConversation(ChatMessageViewModel msg)
    {
        var idx = _activeConversation.Messages.IndexOf(msg.Model);
        if (idx < 0) return;
        var forked = new ConversationRecord
        {
            ProjectId = _activeConversation.ProjectId,
            Title = $"{_activeConversation.Title} (fork)",
            HostMode = _activeConversation.HostMode,
            SshHostId = _activeConversation.SshHostId,
            GitBranch = _activeConversation.GitBranch,
            ProviderId = _activeConversation.ProviderId,
            ModelId = _activeConversation.ModelId,
            ThinkingEffort = _activeConversation.ThinkingEffort,
            WorkspaceMode = _activeConversation.WorkspaceMode,
            PermissionMode = _activeConversation.PermissionMode,
            // Deep-clone pesan agar percakapan asli dan fork tidak saling berbagi referensi mutable
            Messages = _activeConversation.Messages.Take(idx + 1).Select(CloneMessage).ToList()
        };
        _conversations.Insert(0, forked);
        _store.SaveConversation(forked);
        LoadConversationIntoView(forked);
        ShowToast("Conversation forked.", "success");
    }

    public string ExportConversationMarkdown(ConversationRecord? conv = null)
    {
        var target = conv ?? _activeConversation;
        var projectName = ResolveProjectName(target.ProjectId);
        return ConversationExportService.ExportToMarkdown(target, projectName);
    }

    public string ExportConversationHtml(ConversationRecord? conv = null)
    {
        var target = conv ?? _activeConversation;
        var projectName = ResolveProjectName(target.ProjectId);
        return ConversationExportService.ExportToHtml(target, projectName);
    }

    public string GetExportSuggestedFileName(ConversationRecord? conv, string extension)
        => ConversationExportService.BuildSuggestedFileName(conv ?? _activeConversation, extension);

    private string? ResolveProjectName(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        return _projects.FirstOrDefault(p => p.Id.Equals(projectId, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    [RelayCommand]
    private void RequestExportConversationMarkdown(ConversationListItemViewModel? item = null)
    {
        var target = item?.Record ?? _activeConversation;
        ExportConversationRequested?.Invoke(target, "md");
    }

    [RelayCommand]
    private void RequestExportConversationHtml(ConversationListItemViewModel? item = null)
    {
        var target = item?.Record ?? _activeConversation;
        ExportConversationRequested?.Invoke(target, "html");
    }

    private static int EstimateAttachmentModelsTokens(IEnumerable<ContextAttachment> attachments)
    {
        var total = 0;
        foreach (var att in attachments)
        {
            if (att.Kind == AttachmentKind.Image)
            {
                total += TokenCounterService.TokensPerImageEstimate;
            }
            else if (!string.IsNullOrEmpty(att.ContentPreview))
            {
                total += TokenCounterService.CountTokens(att.ContentPreview);
            }
        }
        return total;
    }

    private void UpdateContextRing()
    {
        var prev = Interlocked.Exchange(ref _contextRingDebounceCts, null);
        try
        {
            prev?.Cancel();
            prev?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var estTokens = TokenCounterService.CountConversationTokens(_activeConversation, PromptText)
                        + EstimateAttachmentModelsTokens(Attachments.Select(a => a.Model));
        var window = SelectedModel?.ContextWindow > 0 ? SelectedModel.ContextWindow : 128_000;
        ContextUsageRatio = Math.Clamp((double)estTokens / window, 0, 1);
        var prefix = TokenCounterService.IsUsingAccurateTokenizer ? "" : "~";
        ContextUsageTooltip = $"Context: {prefix}{estTokens:N0} / {window:N0} tokens";
    }

    private void ScheduleContextRingUpdate()
    {
        if (_disposed) return;
        var prev = Interlocked.Exchange(ref _contextRingDebounceCts, null);
        try
        {
            prev?.Cancel();
            prev?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var cts = new CancellationTokenSource();
        _contextRingDebounceCts = cts;
        var token = cts.Token;

        // Ambil snapshot aman di UI thread agar perhitungan background bebas race condition
        var messagesSnapshot = _activeConversation?.Messages.ToList() ?? [];
        var pendingPrompt = PromptText;
        var pendingAttachments = Attachments.Select(a => a.Model).ToList();
        var window = SelectedModel?.ContextWindow > 0 ? SelectedModel.ContextWindow : 128_000;

        FireAndForget(Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120, token).ConfigureAwait(false);
                var snapshotRecord = new ConversationRecord { Messages = messagesSnapshot };
                var estTokens = TokenCounterService.CountConversationTokens(snapshotRecord, pendingPrompt)
                                + EstimateAttachmentModelsTokens(pendingAttachments);
                var ratio = Math.Clamp((double)estTokens / window, 0, 1);
                var prefix = TokenCounterService.IsUsingAccurateTokenizer ? "" : "~";
                var tooltip = $"Context: {prefix}{estTokens:N0} / {window:N0} tokens";

                if (token.IsCancellationRequested || _disposed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || _disposed) return;
                    ContextUsageRatio = ratio;
                    ContextUsageTooltip = tooltip;
                });
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref _contextRingDebounceCts, null, cts);
                cts.Dispose();
            }
        }, token), "UpdateContextRingDebounced");
    }

}
