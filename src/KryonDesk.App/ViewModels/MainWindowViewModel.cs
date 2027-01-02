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

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly AppLogService _log;
    private readonly ProviderRouter _router;
    private readonly AgentOrchestrator _orchestrator;
    private readonly GitService _git;
    private readonly McpClientService _mcp;
    private readonly GitHubUpdateService _updater;
    private readonly WindowStateService _windowStateService;
    private readonly CopilotCliBinaryService? _copilotBinary;
    private readonly CopilotQuotaService? _copilotQuota;
    private readonly SshSessionPool _sshPool;
    private DateTimeOffset _lastQuotaRefresh = DateTimeOffset.MinValue;

    private AppSettings _settings;
    private List<ProviderConfig> _providers;
    private List<ProjectItem> _projects;
    private List<SshHostConfig> _sshHosts;
    private List<ConversationRecord> _conversations;
    private List<AutomationTask> _automations;
    private List<McpPluginConfig> _plugins;
    private ConversationRecord _activeConversation;
    private CancellationTokenSource? _generationCts;
    private string? _generatingConversationId;

    private readonly List<string> _navBackStack = [];
    private readonly List<string> _navForwardStack = [];
    // Ganti instance saat berpindah/membuat percakapan agar turn background lama tidak mengalami concurrent mutation
    private HashSet<string> _sessionApprovedTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deletedConversationIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _approvalGate = new(1, 1);
    private readonly Action<AppLogEntry> _onLogAdded;
    private readonly object _autocompleteCacheLock = new();
    private bool _disposed;
    private bool _isLoadingConversation;
    private CancellationTokenSource? _contextRingDebounceCts;
    private long _autocompleteVersion;
    private string? _cachedSkillsWorkspace;
    private DateTimeOffset _cachedSkillsTime = DateTimeOffset.MinValue;
    private List<PortableSkillItem> _cachedSkills = [];
    private string? _cachedFilesWorkspace;
    private DateTimeOffset _cachedFilesTime = DateTimeOffset.MinValue;
    private List<(string Full, string Rel)> _cachedWorkspaceFiles = [];
    private static readonly TimeSpan AutocompleteCacheTtl = TimeSpan.FromSeconds(10);
    private int _loadedMessageStartIndex;
    private int _earlierLoadVersion;
    private long _gitInfoVersion;
    private long _copilotQuotaVersion;

    public WorkspaceStore Store => _store;
    public WindowStateService WindowStateService => _windowStateService;
    public AppSettings CurrentSettings => _settings;
    public Action<string, string, DesktopNotificationKind, bool>? DesktopNotificationRequested { get; set; }
    public event Action<ConversationRecord, string>? ExportConversationRequested;
    public event Action? ExportBackupRequested;
    public event Action? RestoreBackupRequested;
    public event Action<bool>? ScrollToBottomRequested;
    public event Action? TurnCompletedTrimRequested;
    public string AppVersion => GitHubUpdateService.CurrentVersion;
    public string AppFolder => _store.Paths.AppDirectory;
    public string DataFolder => _store.Paths.DataDirectory;

    // Navigation & Layout state
    [ObservableProperty] private string _activeView = "Chat"; // Chat | Automations | Plugins
    [ObservableProperty] private bool _isSidebarVisible = true;
    [ObservableProperty] private double _sidebarWidth = 260;
    [ObservableProperty] private bool _isProjectsSectionExpanded;
    [ObservableProperty] private bool _isLocalProjectsExpanded;
    [ObservableProperty] private bool _isSshProjectsExpanded;
    [ObservableProperty] private bool _isConversationsSectionExpanded;
    [ObservableProperty] private bool _isRightPanelVisible;
    [ObservableProperty] private double _rightPanelWidth = 420;
    [ObservableProperty] private string _rightPanelTab = "Diff"; // Diff | Logs
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private string _settingsTab = "Accounts"; // Accounts | Providers | Ssh | Agent | General | Usage
    [ObservableProperty] private bool _isAboutOpen;
    [ObservableProperty] private bool _isSearchOpen;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isConfirmOpen;
    [ObservableProperty] private string _confirmTitle = string.Empty;
    [ObservableProperty] private string _confirmMessage = string.Empty;
    private Action? _confirmAction;

    [ObservableProperty] private bool _isRenameModalOpen;
    [ObservableProperty] private string _renameConversationTitle = string.Empty;
    [ObservableProperty] private bool _isLoadingEarlierMessages;
    private ConversationRecord? _renameTarget;

    // Image lightbox preview modal state
    [ObservableProperty] private bool _isImagePreviewOpen;
    [ObservableProperty] private Bitmap? _previewImageBitmap;
    [ObservableProperty] private string _previewImageTitle = string.Empty;
    [ObservableProperty] private string _previewImageSubtitle = string.Empty;

    // Settings observable fields
    [ObservableProperty] private string _displayName = "AKZ";
    [ObservableProperty] private AppFontOptionViewModel? _selectedFontOption;
    [ObservableProperty] private double _chatFontSize = AppFontCatalog.DefaultChatFontSize;
    [ObservableProperty] private IconColorModeOptionViewModel? _selectedIconColorModeOption;
    [ObservableProperty] private string _preferredIdeCommand = "zed";
    [ObservableProperty] private bool _forceSmoothAnimations = true;
    [ObservableProperty] private bool _reducedMotion;
    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private bool _autoGenerateTitles = true;
    [ObservableProperty] private bool _enableDesktopNotifications = true;
    [ObservableProperty] private bool _enableNotificationSound = true;
    [ObservableProperty] private bool _notifyOnlyWhenUnfocused;
    [ObservableProperty] private NotificationSoundOptionViewModel? _selectedNotificationSoundOption;
    [ObservableProperty] private int _notificationVolume = 80;
    [ObservableProperty] private string _customNotificationSoundFileName = string.Empty;
    [ObservableProperty] private int _maxAgentSteps = 15;
    [ObservableProperty] private string _systemPromptOverride = string.Empty;
    private bool _suppressFontPersist;
    private bool _suppressChatFontSizePersist;
    private bool _suppressIconColorPersist;
    private bool _suppressNotificationPersist;
    private bool _suppressSettingsPersist;

    public ObservableCollection<AppFontOptionViewModel> AvailableFonts { get; } = [];
    public FontFamily SelectedFontPreviewFamily => SelectedFontOption?.PreviewFontFamily ?? Services.AppFontManager.CurrentFontFamily;
    public double ChatLineHeight => Math.Round(ChatFontSize * 1.54, 1);
    public double ChatPlanStepFontSize => Math.Max(10.5, ChatFontSize - 0.5);
    public string ChatFontSizeText => $"{ChatFontSize:0.#} px";
    public bool IsCustomChatFontSize => Math.Abs(ChatFontSize - AppFontCatalog.DefaultChatFontSize) > 0.01;

    public ObservableCollection<IconColorModeOptionViewModel> AvailableIconColorModes { get; } = [];

    public ObservableCollection<NotificationSoundOptionViewModel> AvailableNotificationSounds { get; } = [];
    public Action? PreviewNotificationSoundRequested { get; set; }
    public bool IsCustomNotificationSoundSelected => SelectedNotificationSoundOption?.Id == NotificationSoundCatalog.CustomSoundId;
    public string NotificationVolumeText => $"{NotificationVolume}%";
    public string CustomNotificationSoundDisplay => string.IsNullOrWhiteSpace(CustomNotificationSoundFileName)
        ? "No custom WAV selected"
        : CustomNotificationSoundFileName;

    // Active conversation / composer state
    [ObservableProperty] private string _promptText = string.Empty;
    [ObservableProperty] private bool _isGenerating;
    [ObservableProperty] private HostMode _selectedHostMode = HostMode.Local;
    [ObservableProperty] private SshHostConfig? _selectedSshHost;
    [ObservableProperty] private ProjectItem? _selectedProject;
    [ObservableProperty] private string _activeBranchDisplay = "Local Checkout";
    [ObservableProperty] private bool _isActiveProjectGitRepo;
    [ObservableProperty] private ProviderConfig? _selectedProvider;
    [ObservableProperty] private ModelDescriptor? _selectedModel;
    [ObservableProperty] private ThinkingEffort _selectedThinkingEffort = ThinkingEffort.Medium;
    [ObservableProperty] private ModelListItemViewModel? _hoveredModelForEffort;
    [ObservableProperty] private WorkspaceMode _selectedWorkspaceMode = WorkspaceMode.Agent;
    [ObservableProperty] private PermissionMode _selectedPermissionMode = PermissionMode.RequestReview;
    [ObservableProperty] private double _contextUsageRatio;
    [ObservableProperty] private string _contextUsageTooltip = "Context: 0 / 128,000 tokens";
    [ObservableProperty] private PendingApprovalViewModel? _pendingApproval;

    // Autocomplete state
    [ObservableProperty] private bool _isAutocompleteOpen;
    [ObservableProperty] private string _autocompleteMode = string.Empty;

    // Model search state (popover)
    [ObservableProperty] private string _modelSearchQuery = string.Empty;
    [ObservableProperty] private bool _isModelSearchOpen = true;

    // Diff Review state
    private int _diffHighlightVersion;
    [ObservableProperty] private FileDiffRecord? _selectedDiffFile;
    public ObservableCollection<FileDiffRecord> SessionDiffFiles { get; } = [];
    public ObservableCollection<DiffLineViewModel> SelectedDiffLines { get; } = [];

    // Update state (About modal)
    [ObservableProperty] private string _updateStatusText = "Not checked yet";
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private string _latestVersionText = GitHubUpdateService.CurrentVersion;
    [ObservableProperty] private bool _isInstallingUpdate;
    private UpdateInfo? _lastUpdateInfo;

    public bool CanCheckForUpdates => !IsCheckingUpdate && !IsInstallingUpdate;
    public bool CanInstallUpdate => IsUpdateAvailable && !IsCheckingUpdate && !IsInstallingUpdate;

    partial void OnIsCheckingUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    partial void OnIsInstallingUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    partial void OnIsUpdateAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstallUpdate));
    }

    // GitHub Copilot CLI Portable & Live Quota (%) state
    [ObservableProperty] private string _copilotCliStatusText = "Checking Copilot CLI...";
    [ObservableProperty] private bool _isCopilotCliInstalled;
    [ObservableProperty] private bool _isCopilotPortableInstalled;
    [ObservableProperty] private bool _isCopilotUpdateAvailable;
    [ObservableProperty] private string _copilotLatestVersionText = string.Empty;
    [ObservableProperty] private bool _isCopilotInPath;
    [ObservableProperty] private bool _isAddingCopilotToPath;
    [ObservableProperty] private bool _isInstallingCopilotCli;
    [ObservableProperty] private bool _hasCopilotQuota;
    [ObservableProperty] private string _copilotPlanLabel = "GitHub Copilot";
    [ObservableProperty] private string _copilotCreditsSummary = "Configure Fine-Grained PAT";
    [ObservableProperty] private string _copilotCreditsPercentText = "-";
    [ObservableProperty] private double _copilotCreditsProgressValue;
    [ObservableProperty] private double _copilotQuotaRatio;
    [ObservableProperty] private string _copilotCreditsDetail = string.Empty;
    [ObservableProperty] private string _copilotResetLabel = string.Empty;
    [ObservableProperty] private string _copilotQuotaSource = string.Empty;
    [ObservableProperty] private bool _isRefreshingCopilotQuota;

    // Usage summary (khusus provider BYOK / API key; provider berbasis akun seperti Agy & Copilot memakai kartu kuota live tersendiri)
    [ObservableProperty] private long _totalUsageRequests;
    [ObservableProperty] private long _totalUsageTokens;
    [ObservableProperty] private string _totalUsageCostText = "$0.0000";
    [ObservableProperty] private string _usageCostHeaderText = "Est. Cost (USD)";
    [ObservableProperty] private string _monthlyBudgetInputLabel = "Monthly Limit (USD, 0 = off)";
    [ObservableProperty] private string _currencyRateStatusText = string.Empty;
    [ObservableProperty] private bool _isRefreshingCurrencyRates;
    [ObservableProperty] private CurrencyOptionViewModel? _selectedCurrencyOption;
    private bool _suppressCurrencyPersist;
    public ObservableCollection<CurrencyOptionViewModel> AvailableCurrencies { get; } =
        new(CurrencyCatalog.BuiltInCurrencies.Select(c => new CurrencyOptionViewModel { Definition = c }));
    public ObservableCollection<UsageEntryDisplayViewModel> DisplayUsageEntries { get; } = [];
    partial void OnSelectedCurrencyOptionChanged(CurrencyOptionViewModel? value)
    {
        if (_suppressCurrencyPersist || value is null) return;
        _settings.DisplayCurrencyCode = value.Code;
        Services.AppCurrencyManager.Apply(_settings.DisplayCurrencyCode, _settings.CurrencyRatesPerUsd);
        MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(
            _settings.MonthlyByokBudgetUsd,
            _settings.DisplayCurrencyCode,
            _settings.CurrencyRatesPerUsd);
        _store.SaveSettings(_settings);
        foreach (var msg in Messages)
        {
            if (msg.Model.Usage is { TotalTokens: > 0 } u)
            {
                msg.UsageText = $"{u.TotalTokens:N0} tok" +
                                (u.EstimatedCostUsd > 0 ? $" · {Services.AppCurrencyManager.Format(u.EstimatedCostUsd)}" : string.Empty);
            }
        }
        RefreshUsageSummary();
    }
    [ObservableProperty] private string _monthlyByokBudgetText = string.Empty;
    [ObservableProperty] private int _budgetAlertThresholdPercent = 80;
    [ObservableProperty] private string _currentMonthByokCostText = "$0.0000";
    [ObservableProperty] private bool _hasMonthlyBudgetConfigured;
    [ObservableProperty] private string _budgetStatusText = "Disabled";
    [ObservableProperty] private string _budgetDetailText = string.Empty;
    [ObservableProperty] private double _budgetProgressValue;
    [ObservableProperty] private string _budgetBarBrush = "#34d399";
    [ObservableProperty] private string _budgetBadgeForeground = "#9a9aa6";
    [ObservableProperty] private string _budgetBadgeBackground = "#1f1f28";
    [ObservableProperty] private bool _isBudgetAlertActive;
    [ObservableProperty] private string _budgetAlertBannerText = string.Empty;
    [ObservableProperty] private string _backupPassphrase = string.Empty;
    [ObservableProperty] private string _backupPassphraseConfirm = string.Empty;
    [ObservableProperty] private string _backupStatusMessage = string.Empty;
    public bool HasBackupStatusMessage => !string.IsNullOrWhiteSpace(BackupStatusMessage);
    partial void OnBackupStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasBackupStatusMessage));
    private string _lastNotifiedBudgetAlertKey = string.Empty;
    public ObservableCollection<UsageEntry> UsageEntries { get; } = [];
    public ObservableCollection<ProjectCostBreakdownViewModel> ProjectCostBreakdowns { get; } = [];
    public bool HasProjectCostBreakdowns => ProjectCostBreakdowns.Count > 0;
    public bool HasByokUsageProviders => HoverUsageItems.Count > 0;
    public bool HasByokUsageSummary => HoverUsageItems.Count > 0 || UsageEntries.Count > 0 || ProjectCostBreakdowns.Count > 0;

    // SSH editor form
    [ObservableProperty] private string _newSshName = string.Empty;
    [ObservableProperty] private string _newSshHost = string.Empty;
    [ObservableProperty] private int _newSshPort = 22;
    [ObservableProperty] private string _newSshUser = string.Empty;
    [ObservableProperty] private string _newSshKeyFile = string.Empty;
    [ObservableProperty] private string _newSshRemotePath = "~";

    // Automation editor form (memakai SharedHttpClientFactory.Shared dengan SocketsHttpHandler + timeout per-call)
    public IReadOnlyList<AutomationNotificationKind> AvailableAutomationNotificationKinds { get; } =
    [
        AutomationNotificationKind.None,
        AutomationNotificationKind.Telegram,
        AutomationNotificationKind.Discord,
        AutomationNotificationKind.CustomWebhook
    ];
    [ObservableProperty] private string _autoName = string.Empty;
    [ObservableProperty] private int _autoIntervalMinutes = 60;
    [ObservableProperty] private string _autoCronExpression = string.Empty;
    [ObservableProperty] private string _autoPrompt = string.Empty;
    [ObservableProperty] private AutomationNotificationKind _autoNotificationKind = AutomationNotificationKind.None;
    [ObservableProperty] private string _autoWebhookUrl = string.Empty;
    [ObservableProperty] private string _autoTelegramBotToken = string.Empty;
    [ObservableProperty] private string _autoTelegramChatId = string.Empty;
    [ObservableProperty] private bool _autoNotifyOnFailureOnly;
    [ObservableProperty] private AutomationTask? _selectedAutomation;

    public bool IsAutoNotificationEnabled => AutoNotificationKind != AutomationNotificationKind.None;
    public bool IsAutoTelegramSelected => AutoNotificationKind == AutomationNotificationKind.Telegram;
    public bool IsAutoWebhookUrlSelected => AutoNotificationKind is AutomationNotificationKind.Discord or AutomationNotificationKind.CustomWebhook;

    partial void OnAutoNotificationKindChanged(AutomationNotificationKind value)
    {
        OnPropertyChanged(nameof(IsAutoNotificationEnabled));
        OnPropertyChanged(nameof(IsAutoTelegramSelected));
        OnPropertyChanged(nameof(IsAutoWebhookUrlSelected));
    }

    // Plugin (MCP) editor form
    [ObservableProperty] private string _pluginName = string.Empty;
    [ObservableProperty] private string _pluginDesc = string.Empty;
    [ObservableProperty] private McpTransport _pluginTransport = McpTransport.Stdio;
    [ObservableProperty] private string _pluginCommand = string.Empty;
    [ObservableProperty] private string _pluginArgs = string.Empty;
    [ObservableProperty] private string _pluginUrl = string.Empty;
    [ObservableProperty] private McpPluginConfig? _selectedPlugin;

    // Observable collections
    public ObservableCollection<ProjectGroupViewModel> ProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupViewModel> LocalProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupViewModel> SshProjectGroups { get; } = [];
    public ObservableCollection<ConversationListItemViewModel> UnassignedConversations { get; } = [];
    public ObservableCollection<ConversationListItemViewModel> SearchResults { get; } = [];
    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];
    public ObservableCollection<AutocompleteSuggestion> AutocompleteSuggestions { get; } = [];
    public ObservableCollection<ProviderEditorViewModel> ProviderEditors { get; } = [];
    public ObservableCollection<ModelDescriptor> AvailableModels { get; } = [];
    public ObservableCollection<ModelDescriptor> FilteredModels { get; } = [];
    public ObservableCollection<ProviderModelGroupViewModel> ModelGroups { get; } = [];
    public ObservableCollection<EffortOptionViewModel> HoveredEffortOptions { get; } = [];
    public ObservableCollection<ProviderUsageHoverItem> HoverUsageItems { get; } = [];
    public ObservableCollection<ProjectItem> ProjectsList { get; } = [];
    public ObservableCollection<SshHostConfig> SshHostsList { get; } = [];
    public ObservableCollection<string> GitBranches { get; } = [];
    public ObservableCollection<AutomationTask> AutomationsList { get; } = [];
    public ObservableCollection<McpPluginConfig> PluginsList { get; } = [];
    public ObservableCollection<AppLogEntry> LiveLogs { get; } = [];
    public ObservableCollection<ToastItem> Toasts { get; } = [];

    // Computed properties
    public bool IsChatView => ActiveView == "Chat";
    public bool IsAutomationsView => ActiveView == "Automations";
    public bool IsPluginsView => ActiveView == "Plugins";
    public bool IsSwarmView => ActiveView == "Swarm";
    public bool IsEditorView => ActiveView == "Editor";
    public bool HasProjects => ProjectGroups.Count > 0;
    public bool HasLocalProjects => LocalProjectGroups.Count > 0;
    public bool HasSshProjects => SshProjectGroups.Count > 0;
    public int LocalProjectsCount => LocalProjectGroups.Count;
    public int SshProjectsCount => SshProjectGroups.Count;
    public bool HasUnassignedConversations => UnassignedConversations.Count > 0;
    public string ProjectsChevronIcon => IsProjectsSectionExpanded ? "chevron-down" : "chevron-right";
    public string LocalProjectsChevronIcon => IsLocalProjectsExpanded ? "chevron-down" : "chevron-right";
    public string SshProjectsChevronIcon => IsSshProjectsExpanded ? "chevron-down" : "chevron-right";
    public string ConversationsChevronIcon => IsConversationsSectionExpanded ? "chevron-down" : "chevron-right";

    partial void OnIsProjectsSectionExpandedChanged(bool value) => OnPropertyChanged(nameof(ProjectsChevronIcon));
    partial void OnIsLocalProjectsExpandedChanged(bool value) => OnPropertyChanged(nameof(LocalProjectsChevronIcon));
    partial void OnIsSshProjectsExpandedChanged(bool value) => OnPropertyChanged(nameof(SshProjectsChevronIcon));
    partial void OnIsConversationsSectionExpandedChanged(bool value) => OnPropertyChanged(nameof(ConversationsChevronIcon));

    [RelayCommand]
    private void ToggleLocalProjectsSection() => IsLocalProjectsExpanded = !IsLocalProjectsExpanded;

    [RelayCommand]
    private void ToggleSshProjectsSection() => IsSshProjectsExpanded = !IsSshProjectsExpanded;
    public bool IsDiffTab => RightPanelTab == "Diff";
    public bool IsLogsTab => RightPanelTab == "Logs";
    public bool HasSessionDiffs => SessionDiffFiles.Count > 0;
    public IBrush DiffTabForeground => IsDiffTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush LogsTabForeground => IsLogsTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush DiffTabBackground => IsDiffTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;
    public IBrush LogsTabBackground => IsLogsTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;
    public bool ShowEmptyState => Messages.Count == 0 && (_activeConversation?.Messages.Count ?? 0) == 0;
    public int EarlierMessagesCount => Math.Max(0, _loadedMessageStartIndex);
    public bool HasEarlierMessages => _loadedMessageStartIndex > 0;
    public bool ShowEarlierMessagesHeader => IsLoadingEarlierMessages || HasEarlierMessages;
    public string EarlierMessagesButtonText => EarlierMessagesCount == 1
        ? "Load 1 earlier message"
        : $"Load earlier messages ({EarlierMessagesCount} more)";

    private string? _activeTurnUserMessageId;
    private int _totalTurnCount;

    public ObservableCollection<ChatTurnNavDotViewModel> TurnNavDots { get; } = [];
    public bool HasTurnNavDots => _totalTurnCount >= 2;

    public void RefreshTurnNavDots(string? preferredActiveUserMessageId = null)
    {
        var activeId = preferredActiveUserMessageId ?? _activeTurnUserMessageId;
        var summaries = ChatTurnNavigatorHelper.BuildTurns(_activeConversation.Messages);
        _totalTurnCount = summaries.Count;
        var nodes = ChatTurnNavigatorHelper.BuildNavNodes(summaries, _activeConversation.Title);

        TurnNavDots.Clear();
        foreach (var node in nodes)
        {
            TurnNavDots.Add(new ChatTurnNavDotViewModel(node));
        }

        var resolvedActiveId = activeId is not null && summaries.Any(s => string.Equals(s.UserMessageId, activeId, StringComparison.Ordinal))
            ? activeId
            : (summaries.Count > 0 ? summaries[^1].UserMessageId : null);
        SetActiveTurnByMessageId(resolvedActiveId);

        OnPropertyChanged(nameof(HasTurnNavDots));
    }

    public void SetActiveTurnByMessageId(string? userMessageId)
    {
        _activeTurnUserMessageId = userMessageId;
        if (string.IsNullOrWhiteSpace(userMessageId) || TurnNavDots.Count == 0)
        {
            return;
        }

        foreach (var dot in TurnNavDots)
        {
            dot.UpdateActiveMessageId(userMessageId);
        }
    }

    public bool EnsureMessageIndexLoaded(int targetMessageIndex)
    {
        if (targetMessageIndex < 0 || targetMessageIndex >= _activeConversation.Messages.Count)
        {
            return false;
        }

        if (targetMessageIndex < _loadedMessageStartIndex)
        {
            _earlierLoadVersion++;
            var insertCount = _loadedMessageStartIndex - targetMessageIndex;
            for (var i = 0; i < insertCount; i++)
            {
                var msgVm = new ChatMessageViewModel(_activeConversation.Messages[targetMessageIndex + i], _store.Paths.DataDirectory)
                {
                    IsTimelineExpanded = false
                };
                Messages.Insert(i, msgVm);
            }
            _loadedMessageStartIndex = targetMessageIndex;
            IsLoadingEarlierMessages = false;
            NotifyMessageWindowChanged();
        }

        return true;
    }

    partial void OnIsLoadingEarlierMessagesChanged(bool value)
        => OnPropertyChanged(nameof(ShowEarlierMessagesHeader));

    private void NotifyMessageWindowChanged()
    {
        OnPropertyChanged(nameof(EarlierMessagesCount));
        OnPropertyChanged(nameof(HasEarlierMessages));
        OnPropertyChanged(nameof(ShowEarlierMessagesHeader));
        OnPropertyChanged(nameof(EarlierMessagesButtonText));
    }
    public bool HasActiveProject => SelectedProject is not null;
    public bool HasAnyConfiguredProvider
        => _providers.Any(p => p.Enabled && (
            (p.Kind == ProviderKind.AntigravityCli && IsAgyCliInstalled && _accounts.GetActiveAgyAccount() is not null)
            || (p.Kind == ProviderKind.GitHubModels && (p.HasApiKey || (IsCopilotCliInstalled && _accounts.GetActiveCopilotAccount() is not null)))
            || (p.Kind == ProviderKind.CustomOpenAi && !string.IsNullOrWhiteSpace(p.BaseUrl))
            || p.HasApiKey));
    public bool NeedsProviderSetup => !HasAnyConfiguredProvider;
    public bool HasPendingApproval => PendingApproval is not null;
    public bool HasAttachments => Attachments.Count > 0;
    public bool CanSendMessage => !IsGenerating && (!string.IsNullOrWhiteSpace(PromptText) || Attachments.Count > 0);
    public bool HasModelSearchQuery => !string.IsNullOrWhiteSpace(ModelSearchQuery);
    public string ModelFilterSummary => $"{FilteredModels.Count} / {AvailableModels.Count}";
    public bool CanGoBack => _navBackStack.Count > 0;
    public bool CanGoForward => _navForwardStack.Count > 0;
    public string GreetingText => Messages.Count == 0 ? $"Hey {DisplayName}, what should we build today?" : $"Good to see you, {DisplayName}. What's next?";
    public string HostPillText => SelectedHostMode == HostMode.Ssh && SelectedSshHost is not null ? SelectedSshHost.Name : "This computer";
    public string ProjectPillText => SelectedProject?.Name ?? "No Project";
    public string ActiveModelLabel
    {
        get
        {
            if (SelectedModel is null) return "Select Model";
            var effortSuffix = SelectedThinkingEffort == ThinkingEffort.Standard
                ? string.Empty
                : $" · {ModelEffortDetector.GetDisplayLabel(SelectedThinkingEffort)}";

            if (SelectedModel.ProviderKind == ProviderKind.AntigravityCli)
            {
                if (IsOrchestratorModel(SelectedModel))
                {
                    var subName = FormatOrchestratorSubModelName(SelectedModel);
                    return string.IsNullOrWhiteSpace(effortSuffix)
                        ? $"Orchestrator {subName}"
                        : $"Orchestrator {subName}{effortSuffix}";
                }
                return $"{SelectedModel.DisplayName}{effortSuffix}";
            }

            var providerPrefix = string.IsNullOrWhiteSpace(SelectedProvider?.Name)
                ? string.Empty
                : $"{SelectedProvider.Name} · ";
            return $"{providerPrefix}{SelectedModel.DisplayName}{effortSuffix}";
        }
    }
    public string PermissionPillText => SelectedPermissionMode switch
    {
        PermissionMode.Auto => "Auto",
        PermissionMode.Turbo => "Turbo",
        _ => "Request Review"
    };
    public string BreadcrumbText
    {
        get
        {
            if (ShowEmptyState || _activeConversation is null) return string.Empty;
            var proj = SelectedProject?.Name;
            return string.IsNullOrWhiteSpace(proj) ? _activeConversation.Title : $"{proj} / {_activeConversation.Title}";
        }
    }
    public bool HasBreadcrumb => !string.IsNullOrWhiteSpace(BreadcrumbText);
    public int EnabledAutomationsCount => AutomationsList.Count(a => a.Enabled);
    public int EnabledPluginsCount => PluginsList.Count(p => p.Enabled) + _connectors.Count(c => c.IsInstalled && c.Enabled && c.IsConnected);

    public bool IsSettingsProviders => SettingsTab == "Providers";
    public bool IsSettingsSsh => SettingsTab == "Ssh";
    public bool IsSettingsAgent => SettingsTab == "Agent";
    public bool IsSettingsGeneral => SettingsTab == "General";
    public bool IsSettingsAppearance => SettingsTab == "Appearance";
    public bool IsSettingsUsage => SettingsTab == "Usage";

    public bool IsRequestReviewMode => SelectedPermissionMode == PermissionMode.RequestReview;
    public bool IsAutoMode => SelectedPermissionMode == PermissionMode.Auto;
    public bool IsTurboMode => SelectedPermissionMode == PermissionMode.Turbo;
    public bool IsAgentMode => SelectedWorkspaceMode == WorkspaceMode.Agent;
    public bool IsChatOnlyMode => SelectedWorkspaceMode == WorkspaceMode.ChatOnly;
    public string WorkspaceModePillText => SelectedWorkspaceMode == WorkspaceMode.ChatOnly ? "Chat-only" : "Agent";
    public string WorkspaceModeIconName => SelectedWorkspaceMode == WorkspaceMode.ChatOnly ? "chat" : "bot";

    public MainWindowViewModel(
        WorkspaceStore store,
        AppLogService log,
        ProviderRouter router,
        AgentOrchestrator orchestrator,
        GitService git,
        McpClientService mcp,
        GitHubUpdateService updater,
        WindowStateService windowStateService,
        CopilotCliBinaryService? copilotBinary = null,
        CopilotQuotaService? copilotQuota = null,
        AgyCliBinaryService? agyBinary = null,
        AgyUsageService? agyUsage = null,
        ConnectorManagerService? connectorManager = null,
        InteractiveTerminalService? terminal = null,
        SshSessionPool? sshPool = null)
    {
        _store = store;
        _log = log;
        _router = router;
        _orchestrator = orchestrator;
        _git = git;
        _mcp = mcp;
        _updater = updater;
        _windowStateService = windowStateService;
        _copilotBinary = copilotBinary;
        _copilotQuota = copilotQuota;
        _agyBinary = agyBinary;
        _agyUsage = agyUsage;
        _connectorManager = connectorManager;
        _terminal = terminal ?? new InteractiveTerminalService(new SecretRedactor());
        _sshPool = sshPool ?? new SshSessionPool();

        _settings = _store.LoadSettings();
        _providers = _store.LoadProviders();
        _accounts = _store.LoadAccounts(_providers);
        _projects = _store.LoadProjects();
        _sshHosts = _store.LoadSshHosts();
        _conversations = _store.LoadConversations();
        _automations = _store.LoadAutomations();
        _plugins = _store.LoadPlugins();

        _activeConversation = new ConversationRecord();

        ApplySettingsToVm();
        RebuildAccountCollections();
        RebuildProviderCollections();
        _activeConversation = CreateFreshConversation(project: null);
        RebuildSidebarCollections();
        ReloadAuxCollections();
        InitializeConnectors();
        InitializeSwarmDefaults();
        RefreshUsageSummary();

        foreach (var entry in _log.GetRecentEntries())
        {
            LiveLogs.Add(entry);
        }
        _onLogAdded = entry => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            LiveLogs.Add(entry);
            while (LiveLogs.Count > 300)
            {
                LiveLogs.RemoveAt(0);
            }
        });
        _log.LogAdded += _onLogAdded;

        Attachments.CollectionChanged += (_, _) =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(HasAttachments));
            OnPropertyChanged(nameof(CanSendMessage));
            ScheduleContextRingUpdate();
        };

        if (_settings.AutoCheckUpdates)
        {
            FireAndForget(CheckForUpdatesCoreAsync(silentIfUpToDate: true), nameof(CheckForUpdatesCoreAsync));
        }

        FireAndForget(RefreshCopilotStatusAsync(), nameof(RefreshCopilotStatusAsync));
        FireAndForget(RefreshCopilotQuotaAsync(force: false), nameof(RefreshCopilotQuotaAsync));
        FireAndForget(RefreshAgyStatusAsync(), nameof(RefreshAgyStatusAsync));
        FireAndForget(RefreshAgyQuotaAsync(force: false), nameof(RefreshAgyQuotaAsync));
    }

    private void FireAndForget(Task task, string operationName)
    {
        _ = ObserveAsync(task, operationName);
    }

    private async Task ObserveAsync(Task task, string operationName)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Error("UI", $"Background operation '{operationName}' failed", ex);
        }
    }

    partial void OnActiveViewChanged(string value)
    {
        OnPropertyChanged(nameof(IsChatView));
        OnPropertyChanged(nameof(IsAutomationsView));
        OnPropertyChanged(nameof(IsPluginsView));
        OnPropertyChanged(nameof(IsSwarmView));
        OnPropertyChanged(nameof(IsEditorView));
        OnPropertyChanged(nameof(ShowSidePanelFileEditor));
        OnPropertyChanged(nameof(ShowFullEditorControl));
        OnPropertyChanged(nameof(ShowSidePanelImagePreview));
        OnPropertyChanged(nameof(ShowFullEditorImagePreview));
        OnPropertyChanged(nameof(ShowSidePanelBinaryNotice));
        OnPropertyChanged(nameof(ShowFullEditorBinaryNotice));
    }

    partial void OnIsRightPanelVisibleChanged(bool value)
    {
        if (!value) return;
        if (RightPanelTab == "Files" && FileBrowserEntries.Count == 0 && !IsFileBrowserLoading)
        {
            FireAndForget(LoadFileBrowserRootAsync(), nameof(LoadFileBrowserRootAsync));
        }
        else if (RightPanelTab == "Git")
        {
            FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
        }
    }

    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (!value)
        {
            SyncFormFieldsFromSettings();
        }
    }

    partial void OnRightPanelTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsDiffTab));
        OnPropertyChanged(nameof(IsGitTab));
        OnPropertyChanged(nameof(IsTerminalTab));
        OnPropertyChanged(nameof(IsLogsTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(DiffTabForeground));
        OnPropertyChanged(nameof(GitTabForeground));
        OnPropertyChanged(nameof(TerminalTabForeground));
        OnPropertyChanged(nameof(LogsTabForeground));
        OnPropertyChanged(nameof(FilesTabForeground));
        OnPropertyChanged(nameof(DiffTabBackground));
        OnPropertyChanged(nameof(GitTabBackground));
        OnPropertyChanged(nameof(TerminalTabBackground));
        OnPropertyChanged(nameof(LogsTabBackground));
        OnPropertyChanged(nameof(FilesTabBackground));
        if (value == "Files" && FileBrowserEntries.Count == 0 && !IsFileBrowserLoading)
        {
            FireAndForget(LoadFileBrowserRootAsync(), nameof(LoadFileBrowserRootAsync));
        }

        if (value == "Git")
        {
            FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
        }
    }

    partial void OnSettingsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsSettingsAccounts));
        OnPropertyChanged(nameof(IsSettingsProviders));
        OnPropertyChanged(nameof(IsSettingsSsh));
        OnPropertyChanged(nameof(IsSettingsAgent));
        OnPropertyChanged(nameof(IsSettingsGeneral));
        OnPropertyChanged(nameof(IsSettingsAppearance));
        OnPropertyChanged(nameof(IsSettingsUsage));
        RefreshActiveSettingsTabData(value);
    }

    private void RefreshActiveSettingsTabData(string tab)
    {
        if (tab == "Usage")
        {
            RefreshUsageSummary();
            FireAndForget(RefreshAgyQuotaAsync(force: false), nameof(RefreshAgyQuotaAsync));
            FireAndForget(RefreshCopilotQuotaAsync(force: false), nameof(RefreshCopilotQuotaAsync));
        }
        else if (tab == "Accounts")
        {
            FireAndForget(RefreshAgyStatusAsync(), nameof(RefreshAgyStatusAsync));
            FireAndForget(RefreshCopilotStatusAsync(), nameof(RefreshCopilotStatusAsync));
        }
    }

    partial void OnDisplayNameChanged(string value)
    {
        OnPropertyChanged(nameof(GreetingText));
    }

    partial void OnSelectedProjectChanged(ProjectItem? value)
    {
        OnPropertyChanged(nameof(HasActiveProject));
        OnPropertyChanged(nameof(ProjectPillText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        if (!_isLoadingConversation &&
            _activeConversation is not null &&
            ConversationContextGuard.ShouldSyncConversationProject(_activeConversation.Id, _generatingConversationId))
        {
            var projectChanged = !string.Equals(_activeConversation.ProjectId, value?.Id, StringComparison.Ordinal);
            _activeConversation.ProjectId = value?.Id;
            if (projectChanged)
            {
                // Bersihkan worktree/branch dari project sebelumnya agar tool tidak memakai path lama
                _activeConversation.WorktreePath = null;
                _activeConversation.GitBranch = string.Empty;
            }
            PersistActiveConversationMetadataIfSaved();
        }
        if (value is not null)
        {
            SelectedHostMode = value.HostMode;
            SelectedSshHost = value.SshHostId is null ? null : _sshHosts.FirstOrDefault(h => h.Id == value.SshHostId);
            FireAndForget(RefreshGitInfoAsync(value.LocalPath), nameof(RefreshGitInfoAsync));
        }
        else
        {
            GitBranches.Clear();
            IsActiveProjectGitRepo = false;
            ActiveBranchDisplay = "Local Checkout";
        }
        OnFileBrowserContextChanged();
        if (IsRightPanelVisible && IsGitTab)
        {
            FireAndForget(RefreshGitWorkbenchAsync(), nameof(RefreshGitWorkbenchAsync));
        }
    }

    partial void OnSelectedHostModeChanged(HostMode value)
    {
        if (!_isLoadingConversation &&
            _activeConversation is not null &&
            ConversationContextGuard.ShouldSyncConversationProject(_activeConversation.Id, _generatingConversationId))
        {
            _activeConversation.HostMode = value;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(HostPillText));
        OnFileBrowserContextChanged();
    }

    partial void OnSelectedSshHostChanged(SshHostConfig? value)
    {
        if (!_isLoadingConversation &&
            _activeConversation is not null &&
            ConversationContextGuard.ShouldSyncConversationProject(_activeConversation.Id, _generatingConversationId))
        {
            _activeConversation.SshHostId = value?.Id;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(HostPillText));
        OnFileBrowserContextChanged();
    }

    partial void OnSelectedProviderChanged(ProviderConfig? value)
    {
        if (!_isLoadingConversation && _activeConversation is not null)
        {
            _activeConversation.ProviderId = value?.Id;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(ActiveModelLabel));
        NotifyActiveAccountFooterChanged();
    }

    partial void OnSelectedModelChanged(ModelDescriptor? value)
    {
        if (value is not null && !_isLoadingConversation)
        {
            SelectedThinkingEffort = GetModelEffort(value);
        }
        if (!_isLoadingConversation && _activeConversation is not null)
        {
            _activeConversation.ModelId = value?.Id;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(ActiveModelLabel));
        NotifyActiveAccountFooterChanged();
        UpdateContextRing();
    }

    partial void OnSelectedThinkingEffortChanged(ThinkingEffort value)
    {
        if (!_isLoadingConversation && _activeConversation is not null)
        {
            _activeConversation.ThinkingEffort = value;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    partial void OnSelectedWorkspaceModeChanged(WorkspaceMode value)
    {
        if (!_isLoadingConversation && _activeConversation is not null)
        {
            _activeConversation.WorkspaceMode = value;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(IsAgentMode));
        OnPropertyChanged(nameof(IsChatOnlyMode));
        OnPropertyChanged(nameof(WorkspaceModePillText));
        OnPropertyChanged(nameof(WorkspaceModeIconName));
    }

    partial void OnSelectedPermissionModeChanged(PermissionMode value)
    {
        if (!_isLoadingConversation && _activeConversation is not null)
        {
            _activeConversation.PermissionMode = value;
            PersistActiveConversationMetadataIfSaved();
        }
        OnPropertyChanged(nameof(PermissionPillText));
        OnPropertyChanged(nameof(IsRequestReviewMode));
        OnPropertyChanged(nameof(IsAutoMode));
        OnPropertyChanged(nameof(IsTurboMode));
    }

    partial void OnPendingApprovalChanged(PendingApprovalViewModel? value)
        => OnPropertyChanged(nameof(HasPendingApproval));

    partial void OnSearchQueryChanged(string value) => RebuildSearchResults();

    partial void OnPromptTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        UpdateAutocomplete(value);
        ScheduleContextRingUpdate();
    }

    partial void OnIsGeneratingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendMessage));
        OnPropertyChanged(nameof(CanConfirmRewind));
    }

    partial void OnModelSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasModelSearchQuery));
        RebuildFilteredModels();
    }

    partial void OnSelectedDiffFileChanged(FileDiffRecord? value)
    {
        var version = ++_diffHighlightVersion;
        SelectedDiffLines.Clear();
        if (value is null) return;

        var richLines = UnifiedDiffBuilder.BuildRichDiffLines(value);
        var contextLines = new List<(int Index, string Text)>();
        var items = new List<DiffLineViewModel>(richLines.Count);

        for (var i = 0; i < richLines.Count; i++)
        {
            var line = richLines[i];
            if (line.IsContextCodeLine && !string.IsNullOrEmpty(line.Text))
            {
                contextLines.Add((i, line.Text));
            }

            items.Add(new DiffLineViewModel
            {
                Prefix = line.Prefix,
                Text = line.Text,
                BackgroundHex = line.BackgroundHex,
                ForegroundHex = line.ForegroundHex,
                EmphasisBackgroundHex = line.EmphasisBackgroundHex,
                Spans = line.Spans
            });
        }

        foreach (var item in items)
        {
            SelectedDiffLines.Add(item);
        }

        if (contextLines.Count == 0) return;

        var relativePath = value.RelativePath;
        FireAndForget(Task.Run(() =>
        {
            try
            {
                var highlighted = new List<(int Index, List<KryonDesk.App.Controls.HighlightToken> Tokens)>(contextLines.Count);
                foreach (var (idx, text) in contextLines)
                {
                    if (Volatile.Read(ref _diffHighlightVersion) != version)
                    {
                        return;
                    }

                    var tokens = KryonDesk.App.Controls.CodeSyntaxHighlighter.HighlightSingleLine(text, relativePath);
                    if (tokens is { Count: > 0 })
                    {
                        highlighted.Add((idx, tokens));
                    }
                }

                if (highlighted.Count == 0 || Volatile.Read(ref _diffHighlightVersion) != version)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (_diffHighlightVersion != version || !ReferenceEquals(SelectedDiffFile, value))
                    {
                        return;
                    }

                    foreach (var (idx, tokens) in highlighted)
                    {
                        if (idx < 0 || idx >= SelectedDiffLines.Count) continue;
                        var existing = SelectedDiffLines[idx];
                        SelectedDiffLines[idx] = new DiffLineViewModel
                        {
                            Prefix = existing.Prefix,
                            Text = existing.Text,
                            BackgroundHex = existing.BackgroundHex,
                            ForegroundHex = existing.ForegroundHex,
                            EmphasisBackgroundHex = existing.EmphasisBackgroundHex,
                            Spans = existing.Spans,
                            SyntaxTokens = tokens
                        };
                    }
                }, DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                _log.Error("Diff", "Syntax highlight failed", ex);
            }
        }), "HighlightDiffLines");
    }

    partial void OnSelectedFontOptionChanged(AppFontOptionViewModel? value)
    {
        if (value is null) return;
        Services.AppFontManager.ApplyFont(value.FamilyName);
        OnPropertyChanged(nameof(SelectedFontPreviewFamily));
        if (!_suppressFontPersist)
        {
            _settings.FontFamily = value.FamilyName;
            _store.SaveSettings(_settings);
        }
    }

    partial void OnChatFontSizeChanged(double value)
    {
        var normalized = AppFontCatalog.NormalizeChatFontSize(value);
        if (Math.Abs(normalized - value) > 0.001)
        {
            ChatFontSize = normalized;
            return;
        }

        OnPropertyChanged(nameof(ChatLineHeight));
        OnPropertyChanged(nameof(ChatPlanStepFontSize));
        OnPropertyChanged(nameof(ChatFontSizeText));
        OnPropertyChanged(nameof(IsCustomChatFontSize));
        Services.AppFontManager.ApplyChatFontSize(normalized);
        if (!_suppressChatFontSizePersist)
        {
            _settings.ChatFontSize = normalized;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void ResetChatFontSize()
    {
        ChatFontSize = AppFontCatalog.DefaultChatFontSize;
    }

    partial void OnSelectedIconColorModeOptionChanged(IconColorModeOptionViewModel? value)
    {
        if (value is null) return;
        Services.AppIconThemeManager.ApplyMode(value.Mode);
        if (!_suppressIconColorPersist)
        {
            _settings.IconColorMode = IconColorModeCatalog.Normalize(value.Mode);
            _store.SaveSettings(_settings);
        }
    }

    partial void OnForceSmoothAnimationsChanged(bool value)
    {
        Services.AppAnimationPolicy.ForceSmoothAnimations = value;
        if (_suppressSettingsPersist) return;

        var prev = _suppressSettingsPersist;
        _suppressSettingsPersist = true;
        try
        {
            if (value && ReducedMotion) ReducedMotion = false;
        }
        finally
        {
            _suppressSettingsPersist = prev;
        }

        _settings.ForceSmoothAnimations = value;
        _settings.ReducedMotion = ReducedMotion;
        _store.SaveSettings(_settings);
    }

    partial void OnReducedMotionChanged(bool value)
    {
        if (_suppressSettingsPersist) return;

        var prev = _suppressSettingsPersist;
        _suppressSettingsPersist = true;
        try
        {
            if (value && ForceSmoothAnimations) ForceSmoothAnimations = false;
        }
        finally
        {
            _suppressSettingsPersist = prev;
        }

        Services.AppAnimationPolicy.ForceSmoothAnimations = ForceSmoothAnimations;
        _settings.ReducedMotion = value;
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        _store.SaveSettings(_settings);
    }

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        if (_suppressSettingsPersist || _settings.AutoCheckUpdates == value) return;
        _settings.AutoCheckUpdates = value;
        _store.SaveSettings(_settings);
    }

    partial void OnAutoGenerateTitlesChanged(bool value)
    {
        if (_suppressSettingsPersist || _settings.AutoGenerateTitles == value) return;
        _settings.AutoGenerateTitles = value;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableDesktopNotificationsChanged(bool value)
    {
        if (_suppressSettingsPersist || _settings.EnableDesktopNotifications == value) return;
        _settings.EnableDesktopNotifications = value;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableNotificationSoundChanged(bool value)
    {
        if (_suppressSettingsPersist || _settings.EnableNotificationSound == value) return;
        _settings.EnableNotificationSound = value;
        _store.SaveSettings(_settings);
    }

    partial void OnNotifyOnlyWhenUnfocusedChanged(bool value)
    {
        if (_suppressSettingsPersist || _settings.NotifyOnlyWhenUnfocused == value) return;
        _settings.NotifyOnlyWhenUnfocused = value;
        _store.SaveSettings(_settings);
    }

    partial void OnSelectedNotificationSoundOptionChanged(NotificationSoundOptionViewModel? value)
    {
        OnPropertyChanged(nameof(IsCustomNotificationSoundSelected));
        if (_suppressNotificationPersist || value is null) return;
        _settings.NotificationSoundId = NotificationSoundCatalog.NormalizeId(value.Id);
        _store.SaveSettings(_settings);
    }

    partial void OnNotificationVolumeChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 100);
        if (clamped != value)
        {
            NotificationVolume = clamped;
            return;
        }
        OnPropertyChanged(nameof(NotificationVolumeText));
        if (_suppressNotificationPersist) return;
        _settings.NotificationVolume = clamped;
        _store.SaveSettings(_settings);
    }

    partial void OnCustomNotificationSoundFileNameChanged(string value)
    {
        OnPropertyChanged(nameof(CustomNotificationSoundDisplay));
    }

    private void ApplySettingsToVm()
    {
        if (AvailableFonts.Count == 0)
        {
            foreach (var font in AppFontCatalog.BuiltInFonts)
            {
                AvailableFonts.Add(new AppFontOptionViewModel(font, Services.AppFontManager.GetFontFamily(font.FamilyName)));
            }
        }

        if (AvailableIconColorModes.Count == 0)
        {
            foreach (var mode in IconColorModeCatalog.BuiltInModes)
            {
                AvailableIconColorModes.Add(new IconColorModeOptionViewModel(mode));
            }
        }

        if (AvailableNotificationSounds.Count == 0)
        {
            foreach (var sound in NotificationSoundCatalog.BuiltInSounds)
            {
                AvailableNotificationSounds.Add(new NotificationSoundOptionViewModel(sound));
            }
        }

        var normalizedFont = AppFontCatalog.NormalizeFamilyName(_settings.FontFamily);
        _suppressFontPersist = true;
        try
        {
            SelectedFontOption = AvailableFonts.FirstOrDefault(f => f.FamilyName.Equals(normalizedFont, StringComparison.OrdinalIgnoreCase))
                                 ?? AvailableFonts.FirstOrDefault();
            Services.AppFontManager.ApplyFont(normalizedFont);
        }
        finally
        {
            _suppressFontPersist = false;
        }

        var normalizedChatSize = AppFontCatalog.NormalizeChatFontSize(_settings.ChatFontSize);
        _suppressChatFontSizePersist = true;
        try
        {
            ChatFontSize = normalizedChatSize;
            Services.AppFontManager.ApplyChatFontSize(normalizedChatSize);
        }
        finally
        {
            _suppressChatFontSizePersist = false;
        }

        var normalizedIconMode = IconColorModeCatalog.Normalize(_settings.IconColorMode);
        _suppressIconColorPersist = true;
        try
        {
            SelectedIconColorModeOption = AvailableIconColorModes.FirstOrDefault(m => m.Mode == normalizedIconMode)
                                          ?? AvailableIconColorModes.FirstOrDefault();
            Services.AppIconThemeManager.ApplyMode(normalizedIconMode);
        }
        finally
        {
            _suppressIconColorPersist = false;
        }

        InitializeChatAppearanceFromSettings();

        _suppressSettingsPersist = true;
        try
        {
            DisplayName = string.IsNullOrWhiteSpace(_settings.DisplayName) ? "AKZ" : _settings.DisplayName;
            PreferredIdeCommand = string.IsNullOrWhiteSpace(_settings.PreferredIdeCommand) ? "zed" : _settings.PreferredIdeCommand;
            ForceSmoothAnimations = _settings.ForceSmoothAnimations;
            Services.AppAnimationPolicy.ForceSmoothAnimations = ForceSmoothAnimations;
            ReducedMotion = _settings.ReducedMotion;
            AutoCheckUpdates = _settings.AutoCheckUpdates;
            AutoGenerateTitles = _settings.AutoGenerateTitles;
            EnableDesktopNotifications = _settings.EnableDesktopNotifications;
            EnableNotificationSound = _settings.EnableNotificationSound;
            NotifyOnlyWhenUnfocused = _settings.NotifyOnlyWhenUnfocused;
        }
        finally
        {
            _suppressSettingsPersist = false;
        }
        _suppressNotificationPersist = true;
        try
        {
            var soundId = NotificationSoundCatalog.NormalizeId(_settings.NotificationSoundId);
            SelectedNotificationSoundOption = AvailableNotificationSounds.FirstOrDefault(s =>
                s.Id.Equals(soundId, StringComparison.OrdinalIgnoreCase)) ?? AvailableNotificationSounds.FirstOrDefault();
            NotificationVolume = Math.Clamp(_settings.NotificationVolume, 0, 100);
            CustomNotificationSoundFileName = _settings.CustomNotificationSoundFileName ?? string.Empty;
        }
        finally
        {
            _suppressNotificationPersist = false;
        }
        MaxAgentSteps = _settings.MaxAgentSteps;
        SystemPromptOverride = _settings.SystemPromptOverride;
        _suppressCurrencyPersist = true;
        try
        {
            var normalizedCurrency = CurrencyCatalog.NormalizeCode(_settings.DisplayCurrencyCode);
            Services.AppCurrencyManager.Apply(normalizedCurrency, _settings.CurrencyRatesPerUsd);
            SelectedCurrencyOption = AvailableCurrencies.FirstOrDefault(c =>
                c.Code.Equals(normalizedCurrency, StringComparison.OrdinalIgnoreCase))
                ?? AvailableCurrencies.FirstOrDefault();
            MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(
                _settings.MonthlyByokBudgetUsd,
                normalizedCurrency,
                _settings.CurrencyRatesPerUsd);
        }
        finally
        {
            _suppressCurrencyPersist = false;
        }
        BudgetAlertThresholdPercent = Math.Clamp(_settings.BudgetAlertThresholdPercent, 10, 100);
        IsSidebarVisible = _settings.SidebarVisible;
        SidebarWidth = _settings.SidebarWidth >= 200 ? Math.Clamp(_settings.SidebarWidth, 200, 480) : 260;
        IsRightPanelVisible = _settings.RightPanelVisible;
        RightPanelWidth = _settings.RightPanelWidth >= 260 ? Math.Clamp(_settings.RightPanelWidth, 260, 1100) : 420;
        SelectedWorkspaceMode = _settings.DefaultWorkspaceMode;
        SelectedPermissionMode = _settings.DefaultPermissionMode;
        AgyExecutablePath = _settings.AgyExecutablePath ?? string.Empty;
        AgyUseSandbox = _settings.AgyUseSandbox;
        AgyDisableTelemetry = _settings.AgyDisableTelemetry;
    }

    private void RebuildProviderCollections()
    {
        // Tab API Providers hanya menampilkan penyedia berbasis API Key; Antigravity CLI & GitHub Copilot dikelola di tab Accounts
        ProviderEditors.Clear();
        foreach (var p in _providers.Where(x => !x.IsAccountBased))
        {
            ProviderEditors.Add(new ProviderEditorViewModel(p, OnProviderEnabledToggled));
        }

        SyncAccountProviderToggleStates();
        RefreshAvailableModels();
    }

    private void OnProviderEnabledToggled(ProviderEditorViewModel editor)
    {
        editor.Config.Enabled = editor.Enabled;
        _store.SaveProviders(_providers);

        if (editor.Enabled)
        {
            editor.StatusText = editor.Config.HasApiKey ? "Enabled" : "Enabled (awaiting key)";
            editor.StatusColorHex = editor.Config.HasApiKey ? "#34d399" : "#9a9aa6";
        }
        else
        {
            editor.StatusText = "Disabled";
            editor.StatusColorHex = "#666672";
        }

        RefreshAvailableModels();
        RefreshUsageSummary();
        ShowToast($"{editor.Name} {(editor.Enabled ? "enabled" : "disabled")}.", "info");
    }

    private bool IsProviderConfigured(ProviderConfig provider) => provider.Kind switch
    {
        ProviderKind.AntigravityCli => _accounts.GetActiveAgyAccount()?.IsAuthenticated == true,
        ProviderKind.GitHubModels => _accounts.GetActiveCopilotAccount()?.HasPat == true,
        ProviderKind.CustomOpenAi => true,
        _ => provider.HasApiKey
    };

    private static bool IsOrchestratorModel(ModelDescriptor model)
        => model.ProviderKind == ProviderKind.AntigravityCli &&
           (model.Id.Contains("orchestrator", StringComparison.OrdinalIgnoreCase) ||
            model.DisplayName.StartsWith("Orchestrator", StringComparison.OrdinalIgnoreCase));

    private static string FormatOrchestratorSubModelName(ModelDescriptor model)
    {
        var name = AgyAcpClient.NormalizeModelDisplayName(model.Id, model.DisplayName);
        var openIdx = name.IndexOf('(');
        var closeIdx = name.LastIndexOf(')');
        if (openIdx >= 0 && closeIdx > openIdx)
        {
            var inner = name[(openIdx + 1)..closeIdx].Trim();
            if (!string.IsNullOrWhiteSpace(inner))
            {
                if (!inner.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) &&
                    !inner.StartsWith("Claude", StringComparison.OrdinalIgnoreCase) &&
                    !inner.StartsWith("GPT", StringComparison.OrdinalIgnoreCase) &&
                    model.Id.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    return $"Gemini {inner}";
                }
                return inner;
            }
        }
        return name;
    }

    private void RefreshAvailableModels()
    {
        AvailableModels.Clear();

        foreach (var p in _providers.Where(x => x.Enabled))
        {
            foreach (var m in p.CachedModels)
            {
                m.ProviderId = p.Id;
                m.ProviderName = p.Name;
                m.ProviderKind = p.Kind;
                if (p.Kind == ProviderKind.AntigravityCli)
                {
                    m.DisplayName = AgyAcpClient.NormalizeModelDisplayName(m.Id, m.DisplayName);
                }
                ModelEffortDetector.Apply(m);
                AvailableModels.Add(m);
            }
        }

        if (SelectedProvider is null || !_providers.Any(p => p.Id == SelectedProvider.Id && p.Enabled))
        {
            SelectedProvider = _providers.FirstOrDefault(p => p.Id == _settings.DefaultProviderId && p.Enabled)
                               ?? _providers.FirstOrDefault(p => p.Enabled && IsProviderConfigured(p))
                               ?? _providers.FirstOrDefault(p => p.Enabled);
        }

        if (SelectedModel is null || !AvailableModels.Any(m => m.Id == SelectedModel.Id && m.ProviderId == SelectedModel.ProviderId))
        {
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == _settings.DefaultModelId && m.ProviderId == SelectedProvider?.Id)
                            ?? AvailableModels.FirstOrDefault(m => m.ProviderId == SelectedProvider?.Id)
                            ?? AvailableModels.FirstOrDefault();
        }

        // Pastikan SelectedProvider selalu selaras dengan SelectedModel bila provider sebelumnya tidak memiliki model ter-cache
        if (SelectedModel is not null &&
            !string.Equals(SelectedProvider?.Id, SelectedModel.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            SelectedProvider = _providers.FirstOrDefault(p => p.Id == SelectedModel.ProviderId && p.Enabled) ?? SelectedProvider;
        }

        RebuildFilteredModels();
        NotifyActiveAccountFooterChanged();
    }

    private void RebuildFilteredModels()
    {
        var previousExpanded = ModelGroups.ToDictionary(g => g.ProviderId, g => g.IsExpanded, StringComparer.OrdinalIgnoreCase);
        var hasQuery = !string.IsNullOrWhiteSpace(ModelSearchQuery);

        FilteredModels.Clear();
        ModelGroups.Clear();

        var filtered = FilterModels(AvailableModels, ModelSearchQuery).ToList();
        foreach (var model in filtered)
        {
            FilteredModels.Add(model);
        }

        foreach (var grp in filtered.GroupBy(m => m.ProviderId, StringComparer.OrdinalIgnoreCase))
        {
            var first = grp.First();
            var isExpanded = hasQuery
                || (previousExpanded.TryGetValue(grp.Key, out var prev) && prev);

            var vm = new ProviderModelGroupViewModel
            {
                ProviderId = first.ProviderId,
                ProviderName = first.ProviderName,
                ProviderKind = first.ProviderKind,
                TotalCount = grp.Count(),
                IsExpanded = isExpanded
            };

            if (first.ProviderKind == ProviderKind.AntigravityCli)
            {
                var agyList = grp.ToList();
                var orchestratorModels = agyList.Where(IsOrchestratorModel).ToList();
                var addedOrchGroup = false;
                ModelDescriptor? autoModel = null;

                foreach (var model in agyList)
                {
                    if (AgyAcpClient.IsAutoModel(model.Id))
                    {
                        autoModel = model;
                        continue;
                    }

                    if (IsOrchestratorModel(model))
                    {
                        if (addedOrchGroup) continue;
                        addedOrchGroup = true;

                        var activeOrch = orchestratorModels.FirstOrDefault(m =>
                            SelectedModel is not null &&
                            m.Id.Equals(SelectedModel.Id, StringComparison.OrdinalIgnoreCase) &&
                            m.ProviderId.Equals(SelectedModel.ProviderId, StringComparison.OrdinalIgnoreCase))
                            ?? orchestratorModels[0];
                        var activeOrchEffort = GetModelEffort(activeOrch);
                        var isOrchSelected = SelectedModel is not null && IsOrchestratorModel(SelectedModel);
                        var subName = FormatOrchestratorSubModelName(activeOrch);
                        var effLabel = activeOrchEffort == ThinkingEffort.Standard
                            ? string.Empty
                            : $" {ModelEffortDetector.GetDisplayLabel(activeOrchEffort)}";

                        var orchGroupItem = new ModelListItemViewModel(activeOrch, activeOrchEffort, isOrchSelected)
                        {
                            IsOrchestratorGroup = true,
                            DisplayNameOverride = "Orchestrator",
                            SecondaryLabelOverride = $"{subName}{effLabel}"
                        };

                        foreach (var sub in orchestratorModels)
                        {
                            var subEffort = GetModelEffort(sub);
                            var subSelected = SelectedModel is not null &&
                                              SelectedModel.Id.Equals(sub.Id, StringComparison.OrdinalIgnoreCase) &&
                                              SelectedModel.ProviderId.Equals(sub.ProviderId, StringComparison.OrdinalIgnoreCase);
                            orchGroupItem.SubModels.Add(new ModelListItemViewModel(sub, subEffort, subSelected)
                            {
                                IsSubModel = true,
                                DisplayNameOverride = FormatOrchestratorSubModelName(sub)
                            });
                        }

                        vm.Models.Add(orchGroupItem);
                        continue;
                    }

                    var activeEffort = GetModelEffort(model);
                    var isSelected = SelectedModel is not null
                                     && SelectedModel.Id.Equals(model.Id, StringComparison.OrdinalIgnoreCase)
                                     && SelectedModel.ProviderId.Equals(model.ProviderId, StringComparison.OrdinalIgnoreCase);
                    vm.Models.Add(new ModelListItemViewModel(model, activeEffort, isSelected));
                }

                if (autoModel is not null &&
                    (vm.Models.Count == 0 || hasQuery ||
                     (SelectedModel is not null &&
                      SelectedModel.ProviderId.Equals(autoModel.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                      AgyAcpClient.IsAutoModel(SelectedModel.Id))))
                {
                    var isAutoSelected = SelectedModel is not null
                                         && SelectedModel.ProviderId.Equals(autoModel.ProviderId, StringComparison.OrdinalIgnoreCase)
                                         && AgyAcpClient.IsAutoModel(SelectedModel.Id);
                    vm.Models.Add(new ModelListItemViewModel(autoModel, ThinkingEffort.Standard, isAutoSelected));
                }
            }
            else
            {
                foreach (var model in grp)
                {
                    var activeEffort = GetModelEffort(model);
                    var isSelected = SelectedModel is not null
                                     && SelectedModel.Id.Equals(model.Id, StringComparison.OrdinalIgnoreCase)
                                     && SelectedModel.ProviderId.Equals(model.ProviderId, StringComparison.OrdinalIgnoreCase);
                    vm.Models.Add(new ModelListItemViewModel(model, activeEffort, isSelected));
                }
            }

            ModelGroups.Add(vm);
        }

        OnPropertyChanged(nameof(ModelFilterSummary));
    }

    private static string GetModelEffortKey(ModelDescriptor model)
        => $"{model.ProviderId}:{model.Id}";

    public ThinkingEffort GetModelEffort(ModelDescriptor model)
    {
        var key = GetModelEffortKey(model);
        var preferred = _settings.ModelEfforts.TryGetValue(key, out var saved)
            ? saved
            : _settings.DefaultThinkingEffort;
        return ModelEffortDetector.ResolveEffort(model, preferred);
    }

    public void PrepareEffortHover(ModelListItemViewModel item)
    {
        ModelEffortDetector.Apply(item.Model);
        var current = GetModelEffort(item.Model);
        item.ActiveEffort = current;
        HoveredModelForEffort = item;
        HoveredEffortOptions.Clear();

        foreach (var effort in item.Model.SupportedEfforts)
        {
            HoveredEffortOptions.Add(new EffortOptionViewModel
            {
                Effort = effort,
                Label = ModelEffortDetector.GetDisplayLabel(effort),
                Subtitle = ModelEffortDetector.GetSubtitle(effort),
                IsSelected = effort == current
            });
        }
    }

    private void RefreshModelGroupSelectionState()
    {
        foreach (var group in ModelGroups)
        {
            foreach (var item in group.Models)
            {
                if (item.IsOrchestratorGroup)
                {
                    var activeSub = item.SubModels.FirstOrDefault(s =>
                        SelectedModel is not null &&
                        s.ModelId.Equals(SelectedModel.Id, StringComparison.OrdinalIgnoreCase) &&
                        s.ProviderId.Equals(SelectedModel.ProviderId, StringComparison.OrdinalIgnoreCase))
                        ?? item.SubModels.FirstOrDefault();

                    item.IsSelected = SelectedModel is not null && IsOrchestratorModel(SelectedModel);
                    if (activeSub is not null)
                    {
                        var eff = GetModelEffort(activeSub.Model);
                        var effLabel = eff == ThinkingEffort.Standard
                            ? string.Empty
                            : $" {ModelEffortDetector.GetDisplayLabel(eff)}";
                        item.SecondaryLabelOverride = $"{activeSub.DisplayName}{effLabel}";
                    }
                    foreach (var sub in item.SubModels)
                    {
                        sub.ActiveEffort = GetModelEffort(sub.Model);
                        sub.IsSelected = SelectedModel is not null
                                         && SelectedModel.Id.Equals(sub.ModelId, StringComparison.OrdinalIgnoreCase)
                                         && SelectedModel.ProviderId.Equals(sub.ProviderId, StringComparison.OrdinalIgnoreCase);
                    }
                    continue;
                }

                item.ActiveEffort = GetModelEffort(item.Model);
                item.IsSelected = SelectedModel is not null
                                  && SelectedModel.Id.Equals(item.ModelId, StringComparison.OrdinalIgnoreCase)
                                  && SelectedModel.ProviderId.Equals(item.ProviderId, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [RelayCommand]
    private void ToggleModelGroup(ProviderModelGroupViewModel group)
    {
        group.IsExpanded = !group.IsExpanded;
    }

    public void CollapseAllModelGroups()
    {
        foreach (var group in ModelGroups)
        {
            group.IsExpanded = false;
        }
    }

    public static IEnumerable<ModelDescriptor> FilterModels(IEnumerable<ModelDescriptor> source, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return source;
        }

        var tokens = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return source;
        }

        return source.Where(m =>
        {
            var haystack = $"{m.DisplayName} {m.Id} {m.ProviderName}";
            return tokens.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        });
    }

    [RelayCommand]
    private void ClearModelSearch()
    {
        ModelSearchQuery = string.Empty;
        CollapseAllModelGroups();
    }

    [RelayCommand]
    private void ToggleModelSearch()
    {
        IsModelSearchOpen = !IsModelSearchOpen;
    }

    private void RebuildSidebarCollections()
    {
        var expandedState = ProjectGroups.ToDictionary(g => g.Project.Id, g => g.IsExpanded, StringComparer.Ordinal);
        ProjectGroups.Clear();
        LocalProjectGroups.Clear();
        SshProjectGroups.Clear();
        UnassignedConversations.Clear();

        foreach (var proj in _projects.OrderByDescending(p => p.IsPinned).ThenByDescending(p => p.LastOpenedAt))
        {
            var group = new ProjectGroupViewModel(proj)
            {
                IsExpanded = expandedState.TryGetValue(proj.Id, out var isExp) && isExp
            };
            foreach (var conv in _conversations
                         .Where(c => c.ProjectId == proj.Id)
                         .OrderByDescending(c => c.IsPinned)
                         .ThenByDescending(c => c.UpdatedAt))
            {
                var item = new ConversationListItemViewModel(conv) { IsActive = conv.Id == _activeConversation?.Id };
                group.Conversations.Add(item);
            }
            ProjectGroups.Add(group);
            if (proj.HostMode == HostMode.Ssh)
            {
                SshProjectGroups.Add(group);
            }
            else
            {
                LocalProjectGroups.Add(group);
            }
        }

        foreach (var conv in _conversations
                     .Where(c => string.IsNullOrWhiteSpace(c.ProjectId))
                     .OrderByDescending(c => c.IsPinned)
                     .ThenByDescending(c => c.UpdatedAt))
        {
            UnassignedConversations.Add(new ConversationListItemViewModel(conv) { IsActive = conv.Id == _activeConversation?.Id });
        }

        OnPropertyChanged(nameof(HasProjects));
        OnPropertyChanged(nameof(HasLocalProjects));
        OnPropertyChanged(nameof(HasSshProjects));
        OnPropertyChanged(nameof(LocalProjectsCount));
        OnPropertyChanged(nameof(SshProjectsCount));
        OnPropertyChanged(nameof(HasUnassignedConversations));

        ProjectsList.Clear();
        foreach (var p in _projects) ProjectsList.Add(p);
        if (_settings.SidebarWidth <= 0)
        {
            AutoFitSidebarWidth();
        }
        RebuildSearchResults();
    }

    public void AutoFitSidebarWidth()
    {
        var maxChars = "New Conversation".Length + 4;
        foreach (var g in ProjectGroups)
        {
            maxChars = Math.Max(maxChars, g.DisplayHeader.Length + 9);
            foreach (var c in g.Conversations)
            {
                maxChars = Math.Max(maxChars, c.Title.Length + c.RelativeTime.Length + 6);
            }
        }
        foreach (var c in UnassignedConversations)
        {
            maxChars = Math.Max(maxChars, c.Title.Length + c.RelativeTime.Length + 7);
        }

        // Perkiraan lebar karakter monospace IoskeleyMono 12px (~7.4px) + padding/ikon
        var ideal = 52 + (maxChars * 7.6);
        SidebarWidth = Math.Clamp(Math.Round(ideal), 248, 360);
    }

    public void SaveSidebarWidth(double width)
    {
        // Pertahankan sentinel <= 0 untuk mode auto-fit saat aplikasi dibuka ulang
        if (width <= 0)
        {
            _settings.SidebarWidth = 0;
            _store.SaveSettings(_settings);
            return;
        }

        var clamped = Math.Clamp(Math.Round(width), 200, 480);
        SidebarWidth = clamped;
        _settings.SidebarWidth = clamped;
        _store.SaveSettings(_settings);
    }

    public void SaveRightPanelWidth(double width)
    {
        var clamped = Math.Clamp(Math.Round(width), 260, 1100);
        RightPanelWidth = clamped;
        _settings.RightPanelWidth = clamped;
        _store.SaveSettings(_settings);
    }

    private void RebuildSearchResults()
    {
        SearchResults.Clear();
        var q = SearchQuery.Trim();
        IEnumerable<ConversationRecord> matches;
        if (string.IsNullOrEmpty(q))
        {
            matches = _conversations.Take(15);
        }
        else
        {
            // Prioritaskan indeks SQLite FTS5 untuk pencarian cepat; fallback in-memory bila indeks kosong/gagal
            var ftsIds = _store.SearchConversationIds(q, 25);
            if (ftsIds.Count > 0)
            {
                var lookup = _conversations.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
                matches = ftsIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
            }
            else
            {
                matches = _conversations.Where(c =>
                    c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.Messages.Any(m => m.Content.Contains(q, StringComparison.OrdinalIgnoreCase))).Take(25);
            }
        }

        foreach (var c in matches)
        {
            SearchResults.Add(new ConversationListItemViewModel(c));
        }
    }

    private void ReloadAuxCollections()
    {
        SshHostsList.Clear();
        foreach (var h in _sshHosts) SshHostsList.Add(h);

        AutomationsList.Clear();
        foreach (var a in _automations) AutomationsList.Add(a);
        UpdateAutomationsSnapshot();

        PluginsList.Clear();
        var pluginQuery = (PluginsSearchQuery ?? string.Empty).Trim();
        foreach (var p in _plugins)
        {
            if (string.IsNullOrEmpty(pluginQuery) ||
                p.Name.Contains(pluginQuery, StringComparison.OrdinalIgnoreCase) ||
                (p.Description?.Contains(pluginQuery, StringComparison.OrdinalIgnoreCase) == true) ||
                (p.Command?.Contains(pluginQuery, StringComparison.OrdinalIgnoreCase) == true) ||
                (p.EndpointUrl?.Contains(pluginQuery, StringComparison.OrdinalIgnoreCase) == true))
            {
                PluginsList.Add(p);
            }
        }

        OnPropertyChanged(nameof(EnabledAutomationsCount));
        OnPropertyChanged(nameof(EnabledPluginsCount));
        OnPropertyChanged(nameof(HasCustomMcpPlugins));
    }

    private void PersistActiveConversationMetadataIfSaved()
    {
        if (_isLoadingConversation || _activeConversation is null) return;
        if (_deletedConversationIds.Contains(_activeConversation.Id)) return;
        if (_activeConversation.Messages.Count == 0) return;
        if (!_conversations.Any(c => c.Id == _activeConversation.Id)) return;
        _store.SaveConversation(_activeConversation, touchTimestamp: false);
    }

    private ConversationRecord CreateFreshConversation(ProjectItem? project)
    {
        return new ConversationRecord
        {
            ProjectId = project?.Id,
            HostMode = project?.HostMode ?? SelectedHostMode,
            SshHostId = project?.SshHostId ?? SelectedSshHost?.Id,
            ProviderId = SelectedProvider?.Id,
            ModelId = SelectedModel?.Id,
            ThinkingEffort = SelectedThinkingEffort,
            WorkspaceMode = SelectedWorkspaceMode,
            PermissionMode = SelectedPermissionMode
        };
    }

    private async Task RefreshGitInfoAsync(string path)
    {
        var version = Interlocked.Increment(ref _gitInfoVersion);
        try
        {
            GitBranches.Clear();
            var isGit = GitService.IsGitRepository(path);
            IsActiveProjectGitRepo = isGit;
            if (!isGit)
            {
                ActiveBranchDisplay = "Local Checkout";
                return;
            }

            var current = await _git.GetCurrentBranchAsync(path);
            if (Volatile.Read(ref _gitInfoVersion) != version) return;
            var branches = await _git.GetBranchesAsync(path);
            if (Volatile.Read(ref _gitInfoVersion) != version) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _gitInfoVersion) != version) return;
                if (!string.Equals(SelectedProject?.LocalPath, path, StringComparison.OrdinalIgnoreCase)) return;

                GitBranches.Clear();
                foreach (var b in branches) GitBranches.Add(b);
                ActiveBranchDisplay = string.IsNullOrWhiteSpace(current) ? "HEAD" : current;
            });
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Failed to refresh Git info for '{path}'", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _log.LogAdded -= _onLogAdded;

        StopGeneration();
        _terminal.Dispose();
        CancelActiveConnectorOperation();

        var fileBrowserCts = Interlocked.Exchange(ref _fileBrowserCts, null);
        try
        {
            fileBrowserCts?.Cancel();
            fileBrowserCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var swarmCts = Interlocked.Exchange(ref _swarmCts, null);
        try
        {
            swarmCts?.Cancel();
            swarmCts?.Dispose();
        }
        catch (ObjectDisposedException) { }
        var cts = Interlocked.Exchange(ref _generationCts, null);
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        var pending = PendingApproval;
        if (pending is not null)
        {
            pending.Tcs.TrySetCanceled();
            PendingApproval = null;
        }

        var debounceCts = Interlocked.Exchange(ref _contextRingDebounceCts, null);
        try
        {
            debounceCts?.Cancel();
            debounceCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        ChatMessageWindowHelper.ClearAndDispose(Messages);
        ChatMessageWindowHelper.ClearAndDispose(Attachments);

        var openTabs = OpenedFileTabs.ToList();
        SelectedOpenedFile = null;
        OpenedFileTabs.Clear();
        foreach (var tab in openTabs)
        {
            tab.Dispose();
        }

        var oldPreview = PreviewImageBitmap;
        PreviewImageBitmap = null;
        oldPreview?.Dispose();

        // Hanya dispose _approvalGate bila tidak ada turn yang sedang memegangnya
        if (_approvalGate.Wait(0))
        {
            try { _approvalGate.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }
}
