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
        _lastNotifiedBudgetAlertKey = string.Empty;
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

    // Automation editor form
    private static readonly HttpClient AutomationWebhookHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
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

    public ObservableCollection<ChatTurnNavDotViewModel> TurnNavDots { get; } = [];
    public bool HasTurnNavDots => TurnNavDots.Count >= 2;

    public void RefreshTurnNavDots(string? preferredActiveUserMessageId = null)
    {
        var activeId = preferredActiveUserMessageId
                       ?? TurnNavDots.FirstOrDefault(d => d.IsActive)?.UserMessageId;
        var summaries = ChatTurnNavigatorHelper.BuildTurns(_activeConversation.Messages);
        TurnNavDots.Clear();
        ChatTurnNavDotViewModel? matched = null;
        foreach (var summary in summaries)
        {
            var dot = new ChatTurnNavDotViewModel(summary);
            if (activeId is not null && string.Equals(dot.UserMessageId, activeId, StringComparison.Ordinal))
            {
                matched = dot;
            }
            TurnNavDots.Add(dot);
        }

        if (matched is not null)
        {
            matched.IsActive = true;
        }
        else if (TurnNavDots.Count > 0)
        {
            TurnNavDots[^1].IsActive = true;
        }

        OnPropertyChanged(nameof(HasTurnNavDots));
    }

    public void SetActiveTurnByMessageId(string? userMessageId)
    {
        if (string.IsNullOrWhiteSpace(userMessageId) || TurnNavDots.Count == 0)
        {
            return;
        }

        foreach (var dot in TurnNavDots)
        {
            var shouldBeActive = string.Equals(dot.UserMessageId, userMessageId, StringComparison.Ordinal);
            if (dot.IsActive != shouldBeActive)
            {
                dot.IsActive = shouldBeActive;
            }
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
            FireAndForget(CheckForUpdatesAsync(silentIfUpToDate: true), nameof(CheckForUpdatesAsync));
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
        OnPropertyChanged(nameof(IsSettingsUsage));
        if (value == "Usage")
        {
            RefreshUsageSummary();
            FireAndForget(RefreshAgyQuotaAsync(force: false), nameof(RefreshAgyQuotaAsync));
            FireAndForget(RefreshCopilotQuotaAsync(force: false), nameof(RefreshCopilotQuotaAsync));
        }
        else if (value == "Accounts")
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
            _activeConversation.ProjectId = value?.Id;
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
        if (value && ReducedMotion) ReducedMotion = false;
        Services.AppAnimationPolicy.ForceSmoothAnimations = value;
        _settings.ForceSmoothAnimations = value;
        _settings.ReducedMotion = ReducedMotion;
        _store.SaveSettings(_settings);
    }

    partial void OnReducedMotionChanged(bool value)
    {
        if (value && ForceSmoothAnimations) ForceSmoothAnimations = false;
        _settings.ReducedMotion = value;
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        _store.SaveSettings(_settings);
    }

    partial void OnAutoGenerateTitlesChanged(bool value)
    {
        if (_settings.AutoGenerateTitles == value) return;
        _settings.AutoGenerateTitles = value;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableDesktopNotificationsChanged(bool value)
    {
        _settings.EnableDesktopNotifications = value;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableNotificationSoundChanged(bool value)
    {
        _settings.EnableNotificationSound = value;
        _store.SaveSettings(_settings);
    }

    partial void OnNotifyOnlyWhenUnfocusedChanged(bool value)
    {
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

        PluginsList.Clear();
        foreach (var p in _plugins) PluginsList.Add(p);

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

    // ==================== Navigation & Shell Commands ====================

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarVisible = !IsSidebarVisible;
        _settings.SidebarVisible = IsSidebarVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void ToggleRightPanel(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab))
        {
            IsRightPanelVisible = !IsRightPanelVisible;
        }
        else if (IsRightPanelVisible && RightPanelTab == tab)
        {
            IsRightPanelVisible = false;
        }
        else
        {
            RightPanelTab = tab;
            IsRightPanelVisible = true;
        }
        _settings.RightPanelVisible = IsRightPanelVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void SelectRightPanelTab(string tab)
    {
        RightPanelTab = tab;
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    private void UpsertSessionDiff(FileDiffRecord diff)
    {
        var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
        diff.RelativePath = normalized;
        for (var i = 0; i < SessionDiffFiles.Count; i++)
        {
            if (SessionDiffFiles[i].RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                SessionDiffFiles[i] = diff;
                OnPropertyChanged(nameof(HasSessionDiffs));
                return;
            }
        }
        SessionDiffFiles.Add(diff);
        OnPropertyChanged(nameof(HasSessionDiffs));
    }

    [RelayCommand]
    private void OpenView(string view)
    {
        ActiveView = view;
    }

    private void PruneNavigationStacks()
    {
        _navBackStack.RemoveAll(id => _deletedConversationIds.Contains(id) || !_conversations.Any(c => c.Id == id));
        _navForwardStack.RemoveAll(id => _deletedConversationIds.Contains(id) || !_conversations.Any(c => c.Id == id));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NewConversation(ProjectItem? project = null)
    {
        DetachActiveGenerationForConversationSwitch();
        if (_activeConversation.Messages.Count > 0 &&
            !_deletedConversationIds.Contains(_activeConversation.Id) &&
            _conversations.Any(c => c.Id == _activeConversation.Id))
        {
            _navBackStack.Add(_activeConversation.Id);
            _navForwardStack.Clear();
        }
        _sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _activeConversation = CreateFreshConversation(project ?? SelectedProject);
        if (project is not null)
        {
            SelectedProject = project;
            if (project.HostMode == HostMode.Ssh)
            {
                SelectedHostMode = HostMode.Ssh;
                SelectedSshHost = _sshHosts.FirstOrDefault(h => h.Id == project.SshHostId);
                _activeConversation.HostMode = HostMode.Ssh;
                _activeConversation.SshHostId = project.SshHostId;
            }
            else
            {
                SelectedHostMode = HostMode.Local;
                _activeConversation.HostMode = HostMode.Local;
                _activeConversation.SshHostId = null;
            }
        }
        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();
        SelectedDiffFile = null;
        OnPropertyChanged(nameof(HasSessionDiffs));
        ClearAttachmentsAndDispose();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        UpdateContextRing();
        ActiveView = "Chat";
        RebuildSidebarCollections();
    }

    private void ClearMessagesAndDispose()
    {
        _earlierLoadVersion++;
        _loadedMessageStartIndex = 0;
        IsLoadingEarlierMessages = false;
        foreach (var msg in Messages)
        {
            msg.Dispose();
        }
        Messages.Clear();
        NotifyMessageWindowChanged();
        RefreshTurnNavDots();
    }

    private void PopulateWindowedMessages(ConversationRecord record)
    {
        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();

        // Kumpulkan semua diff sesi agar panel Review Diff tetap lengkap meski pesan lama belum dimuat ke UI
        foreach (var msg in record.Messages)
        {
            foreach (var d in msg.FileDiffs)
            {
                UpsertSessionDiff(d);
            }
        }

        var startIdx = ChatMessageWindowHelper.ComputeInitialWindowStart(record.Messages.Count);
        _loadedMessageStartIndex = startIdx;
        for (var i = startIdx; i < record.Messages.Count; i++)
        {
            var vm = new ChatMessageViewModel(record.Messages[i], _store.Paths.DataDirectory) { IsTimelineExpanded = false };
            Messages.Add(vm);
        }

        NotifyMessageWindowChanged();
        RefreshTurnNavDots();
    }

    public async Task<int> LoadEarlierMessagesAsync(Action<Action>? executeWithAnchor = null)
    {
        if (IsLoadingEarlierMessages || _loadedMessageStartIndex <= 0)
        {
            return 0;
        }

        var targetConversation = _activeConversation;
        var loadVersion = ++_earlierLoadVersion;
        IsLoadingEarlierMessages = true;

        try
        {
            // Jeda singkat agar indikator loading sempat tampil halus sebelum batch pesan lama disisipkan di atas
            await Task.Delay(180);

            if (loadVersion != _earlierLoadVersion ||
                !ReferenceEquals(_activeConversation, targetConversation) ||
                _loadedMessageStartIndex <= 0)
            {
                return 0;
            }

            var (newStart, count) = ChatMessageWindowHelper.ComputePrependRange(_loadedMessageStartIndex);
            if (count <= 0)
            {
                return 0;
            }

            var maxIndex = Math.Min(targetConversation.Messages.Count, newStart + count);
            var batch = new List<ChatMessageViewModel>(Math.Max(0, maxIndex - newStart));
            for (var i = newStart; i < maxIndex; i++)
            {
                batch.Add(new ChatMessageViewModel(targetConversation.Messages[i], _store.Paths.DataDirectory)
                {
                    IsTimelineExpanded = false
                });
            }

            if (batch.Count == 0)
            {
                return 0;
            }

            void ApplyPrepend()
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    Messages.Insert(i, batch[i]);
                }
                _loadedMessageStartIndex = newStart;
                IsLoadingEarlierMessages = false;
                NotifyMessageWindowChanged();
            }

            if (executeWithAnchor is not null)
            {
                executeWithAnchor(ApplyPrepend);
            }
            else
            {
                ApplyPrepend();
            }

            return batch.Count;
        }
        finally
        {
            if (loadVersion == _earlierLoadVersion && IsLoadingEarlierMessages)
            {
                IsLoadingEarlierMessages = false;
            }
        }
    }

    public int TrimMessageWindowIfNeeded(bool isAutoScrollPinned, bool forceToTarget = false)
    {
        var trimCount = ChatMessageWindowHelper.ComputeTrimCount(
            Messages.Count,
            isAutoScrollPinned,
            IsGenerating,
            IsLoadingEarlierMessages,
            forceToTarget);
        if (trimCount <= 0)
        {
            return 0;
        }

        var maxSafeTrim = Math.Max(0, _activeConversation.Messages.Count - _loadedMessageStartIndex - ChatMessageWindowHelper.DefaultTrimTargetSize);
        trimCount = Math.Min(trimCount, maxSafeTrim);
        if (trimCount <= 0)
        {
            return 0;
        }

        for (var i = 0; i < trimCount && Messages.Count > 0; i++)
        {
            var oldest = Messages[0];
            Messages.RemoveAt(0);
            oldest.Dispose();
        }

        _loadedMessageStartIndex += trimCount;
        NotifyMessageWindowChanged();
        return trimCount;
    }

    [RelayCommand]
    private void OpenConversation(ConversationListItemViewModel item)
    {
        if (item.Record.Id == _activeConversation.Id && ActiveView == "Chat") return;
        if (_activeConversation.Messages.Count > 0)
        {
            _navBackStack.Add(_activeConversation.Id);
        }
        _navForwardStack.Clear();
        LoadConversationIntoView(item.Record);
        IsSearchOpen = false;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateBack()
    {
        ConversationRecord? prev = null;
        while (_navBackStack.Count > 0)
        {
            var prevId = _navBackStack[^1];
            _navBackStack.RemoveAt(_navBackStack.Count - 1);
            if (prevId == _activeConversation.Id) continue;
            prev = _conversations.FirstOrDefault(c => c.Id == prevId);
            if (prev is not null) break;
        }

        if (prev is not null)
        {
            _navForwardStack.Add(_activeConversation.Id);
            LoadConversationIntoView(prev);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateForward()
    {
        ConversationRecord? next = null;
        while (_navForwardStack.Count > 0)
        {
            var nextId = _navForwardStack[^1];
            _navForwardStack.RemoveAt(_navForwardStack.Count - 1);
            if (nextId == _activeConversation.Id) continue;
            next = _conversations.FirstOrDefault(c => c.Id == nextId);
            if (next is not null) break;
        }

        if (next is not null)
        {
            _navBackStack.Add(_activeConversation.Id);
            LoadConversationIntoView(next);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private void LoadConversationIntoView(ConversationRecord record)
    {
        DetachActiveGenerationForConversationSwitch();
        _sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _isLoadingConversation = true;
        try
        {
            _activeConversation = record;
            // Jangan hapus record.ProjectId bila proyek asalnya sudah dihapus dari _projects
            SelectedProject = record.ProjectId is null ? null : _projects.FirstOrDefault(p => p.Id == record.ProjectId);
            SelectedHostMode = record.HostMode;
            SelectedSshHost = record.SshHostId is null ? null : _sshHosts.FirstOrDefault(h => h.Id == record.SshHostId);
            SelectedWorkspaceMode = record.WorkspaceMode;
            SelectedPermissionMode = record.PermissionMode;

            var resolvedPair = ConversationProviderResolver.ResolveForConversation(
                record.ProviderId,
                record.ModelId,
                _providers,
                AvailableModels,
                _settings.DefaultProviderId,
                _settings.DefaultModelId,
                IsProviderConfigured);
            SelectedProvider = resolvedPair.Provider;
            SelectedModel = resolvedPair.Model;

            SelectedThinkingEffort = SelectedModel is not null
                ? ModelEffortDetector.ResolveEffort(SelectedModel, record.ThinkingEffort)
                : record.ThinkingEffort;

            RefreshModelGroupSelectionState();
            OnPropertyChanged(nameof(ActiveModelLabel));
        }
        finally
        {
            _isLoadingConversation = false;
        }

        PopulateWindowedMessages(record);
        SelectedDiffFile = SessionDiffFiles.LastOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));

        ActiveView = "Chat";
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        UpdateContextRing();
        RebuildSidebarCollections();
        ScrollToBottomRequested?.Invoke(true);
    }

    [RelayCommand]
    private void DeleteConversation(ConversationListItemViewModel item)
    {
        AskConfirm("Delete Conversation", $"Delete \"{item.Title}\" permanently from portable storage?", () =>
        {
            _deletedConversationIds.Add(item.Id);
            if (string.Equals(_generatingConversationId, item.Id, StringComparison.Ordinal))
            {
                DetachActiveGenerationForConversationSwitch();
            }
            _store.DeleteConversation(item.Id);
            _conversations.RemoveAll(c => c.Id == item.Id);
            if (_activeConversation.Id == item.Id)
            {
                NewConversation();
            }
            else
            {
                RebuildSidebarCollections();
            }
            PruneNavigationStacks();
            ShowToast("Conversation deleted.", "info");
        });
    }

    // ==================== Project, Host, Git Commands ====================

    public void AddProjectFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var full = Path.GetFullPath(folderPath);
        var existing = _projects.FirstOrDefault(p => p.LocalPath.Equals(full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.LastOpenedAt = DateTimeOffset.UtcNow;
            if (ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
            {
                SelectedProject = existing;
            }
            else
            {
                ShowToast($"Project '{existing.Name}' is already added. Finish or stop generation to switch.", "warn");
            }
        }
        else
        {
            var proj = new ProjectItem
            {
                Name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                LocalPath = full,
                HostMode = HostMode.Local,
                LastOpenedAt = DateTimeOffset.UtcNow
            };
            _projects.Add(proj);
            if (ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
            {
                SelectedProject = proj;
                ShowToast($"Added project '{proj.Name}'.", "success");
            }
            else
            {
                ShowToast($"Added project '{proj.Name}' (active project stays locked during generation).", "info");
            }
        }
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void RemoveProject(ProjectGroupViewModel group)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating) &&
            SelectedProject?.Id == group.Project.Id)
        {
            ShowToast("Wait for the active response to finish or stop it before removing the active project.", "warn");
            return;
        }

        AskConfirm("Remove Project", $"Remove '{group.Project.Name}' from sidebar? Files on disk will NOT be touched.", () =>
        {
            _projects.RemoveAll(p => p.Id == group.Project.Id);
            _store.SaveProjects(_projects);
            if (SelectedProject?.Id == group.Project.Id)
            {
                SelectedProject = null;
            }
            RebuildSidebarCollections();
            ShowToast($"Removed '{group.Project.Name}' from sidebar.", "info");
        });
    }

    [RelayCommand]
    private void SelectProject(ProjectItem? project)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching projects.", "warn");
            return;
        }

        SelectedProject = project;
        if (project is not null)
        {
            project.LastOpenedAt = DateTimeOffset.UtcNow;
            _store.SaveProjects(_projects);
        }
    }

    [RelayCommand]
    private void SelectLocalHost()
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching hosts.", "warn");
            return;
        }

        SelectedHostMode = HostMode.Local;
        SelectedSshHost = null;
        _activeConversation.HostMode = HostMode.Local;
        _activeConversation.SshHostId = null;
        ShowToast("Switched to local computer.", "info");
    }

    [RelayCommand]
    private void SelectSshHost(SshHostConfig host)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching hosts.", "warn");
            return;
        }

        SelectedHostMode = HostMode.Ssh;
        SelectedSshHost = host;
        _activeConversation.HostMode = HostMode.Ssh;
        _activeConversation.SshHostId = host.Id;
        ShowToast($"Switched to SSH host '{host.Name}'.", "info");
    }

    [RelayCommand]
    private async Task CheckoutBranchAsync(string branch)
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before switching branches.", "warn");
            return;
        }

        if (SelectedProject is null || string.IsNullOrWhiteSpace(branch)) return;
        try
        {
            var (ok, msg) = await _git.CheckoutBranchAsync(SelectedProject.LocalPath, branch);
            if (ok)
            {
                ActiveBranchDisplay = branch;
                _activeConversation.GitBranch = branch;
                PersistActiveConversationMetadataIfSaved();
                ShowToast($"Checked out '{branch}'.", "success");
            }
            else
            {
                ShowToast($"Git checkout failed: {msg}", "error");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", $"Checkout branch '{branch}' failed", ex);
            ShowToast($"Git checkout failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private async Task CreateWorktreeAsync()
    {
        if (!ConversationContextGuard.CanMutateWorkspaceContext(IsGenerating))
        {
            ShowToast("Wait for the active response to finish or stop it before creating a worktree.", "warn");
            return;
        }

        if (SelectedProject is null || !IsActiveProjectGitRepo)
        {
            ShowToast("Worktrees are available for Git repositories.", "warn");
            return;
        }

        try
        {
            var (ok, wtPath, branch, msg) = await _git.CreateWorktreeAsync(SelectedProject.LocalPath);
            if (ok)
            {
                _activeConversation.WorktreePath = wtPath;
                _activeConversation.GitBranch = branch;
                ActiveBranchDisplay = branch;
                PersistActiveConversationMetadataIfSaved();
                ShowToast(msg, "success");
            }
            else
            {
                ShowToast($"Worktree failed: {msg}", "error");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Create worktree failed", ex);
            ShowToast($"Worktree failed: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void OpenInIde()
    {
        var target = _activeConversation.WorktreePath ?? SelectedProject?.LocalPath ?? AppFolder;
        if (!Directory.Exists(target))
        {
            ShowToast("Target folder does not exist.", "warn");
            return;
        }

        var command = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var candidates = new List<string> { command };
        if (command.Equals("zed", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "Zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "Zed.exe"));
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var psi = new ProcessStartInfo(candidate, $"\"{target}\"")
                {
                    UseShellExecute = true
                };
                if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    psi.CreateNoWindow = true;
                }
                Process.Start(psi);
                return;
            }
            catch
            {
                // Coba kandidat path berikutnya
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            ShowToast($"IDE '{command}' not found. Opened folder in Explorer.", "warn");
        }
        catch (Exception ex)
        {
            ShowToast($"Failed to open IDE: {ex.Message}", "error");
        }
    }

    // Ekstensi file teks/kode yang aman dibuka di Notepad bila Preferred IDE tidak ditemukan (tanpa mengeksekusi script)
    private static readonly HashSet<string> SafeTextFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".fs", ".vb", ".axaml", ".xaml", ".xml", ".csproj", ".fsproj", ".slnx", ".sln",
        ".props", ".targets", ".manifest", ".config", ".json", ".jsonc", ".yml", ".yaml", ".toml", ".ini",
        ".env", ".gitignore", ".editorconfig", ".md", ".markdown", ".mdx", ".txt", ".log", ".csv", ".tsv",
        ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".bat", ".cmd",
        ".js", ".mjs", ".cjs", ".jsx", ".ts", ".mts", ".cts", ".tsx",
        ".py", ".go", ".rs", ".java", ".kt", ".kts", ".c", ".h", ".cpp", ".hpp",
        ".html", ".htm", ".css", ".scss", ".less", ".sql", ".svg", ".dockerfile"
    };

    public void OpenLocalFileInEditor(string localPath, int? startLine = null, int? endLine = null)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(localPath);
        }
        catch (Exception ex)
        {
            _log.Warn("UI", $"Blocked invalid local file link '{localPath}': {ex.Message}");
            ShowToast("Invalid file path.", "warn");
            return;
        }

        var isFile = File.Exists(fullPath);
        var isDir = !isFile && Directory.Exists(fullPath);
        if (!isFile && !isDir)
        {
            ShowToast("File not found on disk.", "warn");
            return;
        }

        // Batasi pembukaan link file:// hanya pada workspace/proyek terdaftar serta folder aplikasi/data
        if (!IsPathInsideAnyTrustedRoot(fullPath))
        {
            _log.Warn("Security", $"Blocked opening file outside workspace folders: {fullPath}");
            ShowToast("Blocked opening file outside workspace folders.", "warn");
            return;
        }

        var command = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var lineArg = startLine.HasValue && startLine.Value >= 1 ? startLine.Value : (int?)null;
        if (TryLaunchInPreferredIde(command, fullPath, isFile, lineArg))
        {
            return;
        }

        try
        {
            if (isDir)
            {
                var expPsi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                expPsi.ArgumentList.Add(fullPath);
                Process.Start(expPsi);
                return;
            }

            var fileName = Path.GetFileName(fullPath);
            var ext = Path.GetExtension(fullPath);
            var isText = SafeTextFileExtensions.Contains(ext)
                         || fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals("Makefile", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals(".env", StringComparison.OrdinalIgnoreCase);

            if (isText)
            {
                // Buka file teks/script di Notepad agar file seperti .ps1/.bat/.js tidak pernah dieksekusi otomatis
                var notePsi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
                notePsi.ArgumentList.Add(fullPath);
                Process.Start(notePsi);
            }
            else
            {
                var expPsi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                expPsi.ArgumentList.Add($"/select,{fullPath}");
                Process.Start(expPsi);
            }
        }
        catch (Exception ex)
        {
            _log.Error("UI", $"Failed to open local file '{fullPath}'", ex);
            ShowToast($"Failed to open file: {ex.Message}", "error");
        }
    }

    private bool IsPathInsideAnyTrustedRoot(string fullPath)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_activeConversation?.WorktreePath))
        {
            roots.Add(_activeConversation.WorktreePath);
        }
        if (!string.IsNullOrWhiteSpace(SelectedProject?.LocalPath))
        {
            roots.Add(SelectedProject.LocalPath);
        }
        foreach (var p in _projects)
        {
            if (!string.IsNullOrWhiteSpace(p.LocalPath))
            {
                roots.Add(p.LocalPath);
            }
        }
        if (!string.IsNullOrWhiteSpace(AppFolder)) roots.Add(AppFolder);
        if (!string.IsNullOrWhiteSpace(DataFolder)) roots.Add(DataFolder);

        foreach (var rawRoot in roots)
        {
            try
            {
                var rootFull = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullPath.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var prefix = rootFull + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Abaikan root path yang tidak valid
            }
        }

        return false;
    }

    private static bool TryLaunchInPreferredIde(string command, string fullPath, bool isFile, int? startLine)
    {
        var candidates = new List<string> { command };
        if (command.Equals("zed", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "Zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "Zed.exe"));
            }
        }

        var pathWithLine = isFile && startLine.HasValue ? $"{fullPath}:{startLine.Value}" : fullPath;
        var baseName = Path.GetFileNameWithoutExtension(command).ToLowerInvariant();
        var isZed = baseName is "zed";
        var isVsCodeFamily = baseName is "code" or "cursor" or "windsurf";

        foreach (var rawCandidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var resolved = ResolveExecutableOnPath(rawCandidate);
            if (resolved is null)
            {
                continue;
            }

            try
            {
                var ext = Path.GetExtension(resolved);
                var isBatch = ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                              ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);

                var ideArgs = new List<string>();
                if (isVsCodeFamily && isFile)
                {
                    ideArgs.Add("-g");
                    ideArgs.Add(pathWithLine);
                }
                else if (isZed && isFile)
                {
                    ideArgs.Add(pathWithLine);
                }
                else
                {
                    ideArgs.Add(fullPath);
                }

                ProcessStartInfo psi;
                if (isBatch)
                {
                    psi = new ProcessStartInfo("cmd.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("/d");
                    psi.ArgumentList.Add("/v:off");
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add(resolved);
                    foreach (var a in ideArgs) psi.ArgumentList.Add(a);
                }
                else
                {
                    psi = new ProcessStartInfo(resolved)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    foreach (var a in ideArgs) psi.ArgumentList.Add(a);
                }

                Process.Start(psi);
                return true;
            }
            catch
            {
                // Coba kandidat executable berikutnya
            }
        }

        return false;
    }

    private static string? ResolveExecutableOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (Path.IsPathRooted(command))
        {
            return File.Exists(command) ? command : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var hasExt = !string.IsNullOrEmpty(Path.GetExtension(command));
        var probeExts = hasExt ? new[] { string.Empty } : [".exe", ".cmd", ".bat"];

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in probeExts)
            {
                try
                {
                    var full = Path.Combine(dir, command + ext);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    [RelayCommand]
    private void ToggleProjectExpand(ProjectGroupViewModel group)
        => group.IsExpanded = !group.IsExpanded;

    [RelayCommand]
    private void ToggleProjectsSection()
        => IsProjectsSectionExpanded = !IsProjectsSectionExpanded;

    [RelayCommand]
    private void ToggleConversationsSection()
        => IsConversationsSectionExpanded = !IsConversationsSectionExpanded;

    [RelayCommand]
    private void OpenRenameConversation(ConversationListItemViewModel item)
    {
        _renameTarget = item.Record;
        RenameConversationTitle = item.Title;
        IsRenameModalOpen = true;
    }

    [RelayCommand]
    private void ConfirmRenameConversation()
    {
        if (_renameTarget is null)
        {
            IsRenameModalOpen = false;
            return;
        }

        var trimmed = RenameConversationTitle.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ShowToast("Conversation title cannot be empty.", "warn");
            return;
        }

        _renameTarget.Title = trimmed;
        _renameTarget.HasCustomTitle = true;
        _store.SaveConversation(_renameTarget, touchTimestamp: false);
        IsRenameModalOpen = false;
        _renameTarget = null;
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        RebuildSidebarCollections();
        ShowToast("Conversation renamed.", "success");
    }

    [RelayCommand]
    private void CancelRenameConversation()
    {
        IsRenameModalOpen = false;
        _renameTarget = null;
    }

    [RelayCommand]
    private void ToggleSegmentExpand(AssistantSegmentViewModel seg)
        => seg.IsExpanded = !seg.IsExpanded;

    [RelayCommand]
    private void ToggleSegmentReasoning(AssistantSegmentViewModel seg)
        => seg.IsReasoningExpanded = !seg.IsReasoningExpanded;

    [RelayCommand]
    private void NewStandaloneConversation()
    {
        SelectedProject = null;
        NewConversation(null);
    }

    [RelayCommand]
    private void TogglePinProject(ProjectGroupViewModel group)
    {
        group.Project.IsPinned = !group.Project.IsPinned;
        group.IsPinned = group.Project.IsPinned;
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void TogglePinConversation(ConversationListItemViewModel item)
    {
        item.Record.IsPinned = !item.Record.IsPinned;
        item.IsPinned = item.Record.IsPinned;
        _store.SaveConversation(item.Record, touchTimestamp: false);
        RebuildSidebarCollections();
    }

    // ==================== Model & Permission Selection ====================

    [RelayCommand]
    private void SelectModel(ModelDescriptor model)
    {
        SelectModelWithEffort(model, GetModelEffort(model));
    }

    public void SelectModelWithEffort(ModelDescriptor model, ThinkingEffort effort)
    {
        var resolved = ModelEffortDetector.ResolveEffort(model, effort);
        var key = GetModelEffortKey(model);
        _settings.ModelEfforts[key] = resolved;
        SelectedProvider = _providers.FirstOrDefault(p => p.Id == model.ProviderId) ?? SelectedProvider;
        SelectedModel = model;
        SelectedThinkingEffort = resolved;

        _activeConversation.ProviderId = SelectedProvider?.Id;
        _activeConversation.ModelId = model.Id;
        _activeConversation.ThinkingEffort = resolved;
        _settings.DefaultProviderId = SelectedProvider?.Id;
        _settings.DefaultModelId = model.Id;
        _settings.DefaultThinkingEffort = resolved;
        _store.SaveSettings(_settings);

        RefreshModelGroupSelectionState();
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    [RelayCommand]
    private void SetWorkspaceMode(string mode)
    {
        if (Enum.TryParse<WorkspaceMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedWorkspaceMode = parsed;
            _settings.DefaultWorkspaceMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void SetPermissionMode(string mode)
    {
        if (Enum.TryParse<PermissionMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedPermissionMode = parsed;
            _settings.DefaultPermissionMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void OpenSettings(string tab = "Accounts")
    {
        SettingsTab = tab;
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void OpenAbout() => IsAboutOpen = true;

    [RelayCommand]
    private void CloseAbout() => IsAboutOpen = false;

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (IsSearchOpen) RebuildSearchResults();
    }

    // ==================== Context Attachments & Autocomplete ====================

    public void AttachFile(string fullPath)
    {
        if (!File.Exists(fullPath)) return;
        if (ImageAttachmentHelper.IsSupportedImageExtension(fullPath))
        {
            AttachImageFile(fullPath);
            return;
        }

        var preview = string.Empty;
        try
        {
            var raw = File.ReadAllText(fullPath);
            preview = raw.Length > 4000 ? raw[..4000] + "\n...[truncated]" : raw;
        }
        catch { }

        var att = new ContextAttachment
        {
            Kind = AttachmentKind.File,
            Label = Path.GetFileName(fullPath),
            Path = fullPath,
            ContentPreview = preview
        };
        Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(HasAttachments));
    }

    public void AttachClipboardImage(byte[] pngBytes, int width, int height)
    {
        try
        {
            var label = $"Screenshot {DateTimeOffset.Now:HH:mm:ss}.png";
            var att = ImageAttachmentHelper.SaveImageBytes(
                _store.Paths.DataDirectory,
                pngBytes,
                "image/png",
                label,
                width,
                height);
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
            OnPropertyChanged(nameof(HasAttachments));
            var dims = width > 0 && height > 0 ? $" ({width}x{height})" : string.Empty;
            ShowToast($"Pasted screenshot{dims}.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to save clipboard image", ex);
            ShowToast($"Failed to paste image: {ex.Message}", "error");
        }
    }

    public void AttachImageFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return;
            if (!ImageAttachmentHelper.IsSupportedImageExtension(fullPath))
            {
                ShowToast($"Unsupported image format: {Path.GetExtension(fullPath)}", "warn");
                return;
            }

            var ext = Path.GetExtension(fullPath)?.ToLowerInvariant();
            var rawBytes = File.ReadAllBytes(fullPath);
            var width = 0;
            var height = 0;

            try
            {
                using var dimStream = new MemoryStream(rawBytes);
                using var bmp = new Bitmap(dimStream);
                width = bmp.PixelSize.Width;
                height = bmp.PixelSize.Height;

                // Konversi BMP ke PNG agar kompatibel dengan OpenAI, Anthropic, Gemini, dan Copilot ACP
                if (ext == ".bmp")
                {
                    using var pngStream = new MemoryStream();
                    bmp.Save(pngStream, PngBitmapEncoderOptions.Default);
                    var pngLabel = Path.ChangeExtension(Path.GetFileName(fullPath), ".png");
                    var bmpAtt = ImageAttachmentHelper.SaveImageBytes(
                        _store.Paths.DataDirectory,
                        pngStream.ToArray(),
                        "image/png",
                        pngLabel,
                        width,
                        height);
                    Attachments.Add(new AttachmentViewModel(bmpAtt, _store.Paths.DataDirectory));
                    OnPropertyChanged(nameof(HasAttachments));
                    ShowToast($"Attached image {pngLabel}.", "success");
                    return;
                }
            }
            catch
            {
                if (ext == ".bmp")
                {
                    ShowToast("Failed to convert BMP image to PNG.", "error");
                    return;
                }
            }

            var att = ImageAttachmentHelper.ImportImageFile(_store.Paths.DataDirectory, fullPath, width, height);
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
            OnPropertyChanged(nameof(HasAttachments));
            ShowToast($"Attached image {att.Label}.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to attach image file", ex);
            ShowToast($"Failed to attach image: {ex.Message}", "error");
        }
    }

    public void AttachFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath)) return;
        var att = new ContextAttachment
        {
            Kind = AttachmentKind.Folder,
            Label = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar)),
            Path = folderPath
        };
        Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(HasAttachments));
    }

    private void ClearAttachmentsAndDispose()
    {
        var items = Attachments.ToList();
        Attachments.Clear();
        foreach (var att in items)
        {
            att.Dispose();
        }
        OnPropertyChanged(nameof(HasAttachments));
    }

    [RelayCommand]
    private async Task AttachGitDiffAsync()
    {
        if (SelectedProject is null && string.IsNullOrWhiteSpace(_activeConversation.WorktreePath))
        {
            ShowToast("Select a project first to attach Git diff.", "warn");
            return;
        }
        var workspaceDir = ResolveActiveWorkspaceDir();
        try
        {
            var (ok, diff) = await _git.GetDiffTextAsync(workspaceDir);
            if (!ok || string.IsNullOrWhiteSpace(diff))
            {
                ShowToast("No unstaged Git diff found.", "info");
                return;
            }
            var att = new ContextAttachment
            {
                Kind = AttachmentKind.Diff,
                Label = "Working Diff",
                Path = workspaceDir,
                ContentPreview = diff.Length > 6000 ? diff[..6000] + "\n...[truncated]" : diff
            };
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
            OnPropertyChanged(nameof(HasAttachments));
            ShowToast("Attached active Git diff.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Git", "Attach git diff failed", ex);
            ShowToast($"Failed to read Git diff: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentViewModel att)
    {
        if (Attachments.Remove(att))
        {
            att.Dispose();
        }
        OnPropertyChanged(nameof(HasAttachments));
    }

    [RelayCommand]
    private void OpenImagePreview(AttachmentViewModel? att)
    {
        if (att is null || !att.IsImage) return;
        if (string.IsNullOrWhiteSpace(att.FullPath) || !File.Exists(att.FullPath))
        {
            ShowToast("Image file is no longer available in data/attachments.", "warn");
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(att.FullPath);
            using var ms = new MemoryStream(bytes);
            var fullBitmap = new Bitmap(ms);
            // Tukar referensi sebelum dispose bitmap lama agar <Image> tidak membaca bitmap yang sudah di-dispose
            var oldBitmap = PreviewImageBitmap;
            PreviewImageBitmap = fullBitmap;
            oldBitmap?.Dispose();
            PreviewImageTitle = att.Label;
            PreviewImageSubtitle = att.MetadataText;
            IsImagePreviewOpen = true;
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to open image preview", ex);
            ShowToast($"Unable to preview image: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void CloseImagePreview()
    {
        IsImagePreviewOpen = false;
        var oldBitmap = PreviewImageBitmap;
        PreviewImageBitmap = null;
        oldBitmap?.Dispose();
        PreviewImageTitle = string.Empty;
        PreviewImageSubtitle = string.Empty;
    }

    [RelayCommand]
    private void InsertPrefix(string prefix)
    {
        if (!PromptText.EndsWith(' ') && PromptText.Length > 0) PromptText += " ";
        PromptText += prefix;
    }

    private void UpdateAutocomplete(string text)
    {
        AutocompleteSuggestions.Clear();
        if (string.IsNullOrEmpty(text))
        {
            Interlocked.Increment(ref _autocompleteVersion);
            IsAutocompleteOpen = false;
            return;
        }

        var lastToken = text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.None).LastOrDefault() ?? string.Empty;
        var hasWorkspace = SelectedProject is not null || !string.IsNullOrWhiteSpace(_activeConversation.WorktreePath);
        var workspaceDir = hasWorkspace ? ResolveActiveWorkspaceDir() : null;

        if (lastToken.StartsWith('/'))
        {
            AutocompleteMode = "/";
            var cmds = new (string Cmd, string Desc, string Icon)[]
            {
                ("/compact", "Compact earlier messages into a concise summary to save tokens", "sliders"),
                ("/remember", "Save a project fact/decision to persistent memory (data/memory/)", "book"),
                ("/memory", "Inspect or clear persistent project memory (/memory clear)", "book"),
                ("/rules", "Inspect active project rules (AGENTS.md/.kryonrules) & portable skills", "shield"),
                ("/rewind", "Rewind conversation & files to an earlier turn (Esc×2)", "refresh"),
                ("/undo", "Undo recent turn(s) — alias for /rewind", "refresh"),
                ("/clear", "Clear active conversation", "trash"),
                ("/diff", "Open Diff Review panel", "file-edit"),
                ("/git", "Attach active Git diff", "git-branch"),
                ("/workbench", "Open Interactive Git Workbench panel", "git-commit"),
                ("/terminal", "Open Built-in Terminal panel", "terminal"),
                ("/swarm", "Open Multi-Agent Swarm (parallel worktrees)", "git-fork"),
                ("/usage", "View token usage & live quotas", "cpu"),
                ("/export", "Export active conversation (/export md | /export html)", "download"),
                ("/settings", "Open Accounts & API settings", "settings"),
                ("/review", "Ask AI to review code & find bugs", "search"),
                ("/help", "Show available slash commands & portable skills", "info")
            };
            foreach (var c in cmds.Where(x => x.Cmd.StartsWith(lastToken, StringComparison.OrdinalIgnoreCase)))
            {
                AutocompleteSuggestions.Add(new AutocompleteSuggestion
                {
                    Kind = "/",
                    Title = c.Cmd,
                    Subtitle = c.Desc,
                    InsertValue = c.Cmd,
                    IconName = c.Icon
                });
            }
            IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;

            // Muat Portable Skills di background dengan cache singkat agar pengetikan tetap mulus
            var version = Interlocked.Increment(ref _autocompleteVersion);
            var skillsDir = _store.Paths.SkillsDirectory;
            var filter = lastToken;
            FireAndForget(Task.Run(() =>
            {
                var skills = GetCachedSkills(skillsDir, workspaceDir);
                if (Volatile.Read(ref _autocompleteVersion) != version || _disposed) return;

                var matched = skills
                    .Where(s => ("/" + s.Name).StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                    .Select(s => new AutocompleteSuggestion
                    {
                        Kind = "/",
                        Title = "/" + s.Name,
                        Subtitle = $"[{(s.IsProjectLocal ? "Project skill" : "Portable skill")}] {s.Description}",
                        InsertValue = "/" + s.Name,
                        IconName = "sparkles"
                    })
                    .ToList();

                if (matched.Count == 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _autocompleteVersion) != version || _disposed) return;
                    foreach (var item in matched)
                    {
                        AutocompleteSuggestions.Add(item);
                    }
                    IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;
                });
            }), "AutocompleteSkills");
        }
        else if (lastToken.StartsWith('@'))
        {
            AutocompleteMode = "@";
            var filter = lastToken[1..];

            // 1. Active Connectors (@GitHub, @Cloudflare, @Gmail, @GoogleDrive, @OneDrive, ...)
            foreach (var conn in GetActiveConnectorsSnapshot())
            {
                var handleNoAt = conn.Handle.TrimStart('@');
                if (string.IsNullOrEmpty(filter) ||
                    handleNoAt.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    conn.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    AutocompleteSuggestions.Add(new AutocompleteSuggestion
                    {
                        Kind = "@",
                        Title = conn.Handle,
                        Subtitle = $"Connector · {conn.Description}",
                        InsertValue = conn.Handle,
                        IconName = conn.IconName
                    });
                }
            }
            IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;

            // 2. Workspace files di background dengan cache singkat + version guard
            if (!string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir))
            {
                var version = Interlocked.Increment(ref _autocompleteVersion);
                var targetDir = workspaceDir;
                FireAndForget(Task.Run(() =>
                {
                    var cachedFiles = GetCachedWorkspaceFiles(targetDir);
                    if (Volatile.Read(ref _autocompleteVersion) != version || _disposed) return;

                    var matched = cachedFiles
                        .Where(x => string.IsNullOrEmpty(filter) || x.Rel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        .Take(10)
                        .Select(f => new AutocompleteSuggestion
                        {
                            Kind = "@",
                            Title = Path.GetFileName(f.Full),
                            Subtitle = f.Rel,
                            InsertValue = $"@{f.Rel}",
                            FullPath = f.Full,
                            IconName = "file"
                        })
                        .ToList();

                    if (matched.Count == 0) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _autocompleteVersion) != version || _disposed) return;
                        foreach (var item in matched)
                        {
                            AutocompleteSuggestions.Add(item);
                        }
                        IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;
                    });
                }), "AutocompleteWorkspaceFiles");
            }
            else
            {
                Interlocked.Increment(ref _autocompleteVersion);
            }
        }
        else
        {
            Interlocked.Increment(ref _autocompleteVersion);
            IsAutocompleteOpen = false;
        }
    }

    private List<PortableSkillItem> GetCachedSkills(string skillsDir, string? workspaceDir)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_autocompleteCacheLock)
        {
            if (string.Equals(_cachedSkillsWorkspace, workspaceDir, StringComparison.OrdinalIgnoreCase) &&
                (now - _cachedSkillsTime) < AutocompleteCacheTtl)
            {
                return _cachedSkills;
            }
        }

        var loaded = ProjectContextService.LoadSkills(skillsDir, workspaceDir);
        lock (_autocompleteCacheLock)
        {
            _cachedSkillsWorkspace = workspaceDir;
            _cachedSkillsTime = now;
            _cachedSkills = loaded;
        }
        return loaded;
    }

    private List<(string Full, string Rel)> GetCachedWorkspaceFiles(string workspaceDir)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_autocompleteCacheLock)
        {
            if (string.Equals(_cachedFilesWorkspace, workspaceDir, StringComparison.OrdinalIgnoreCase) &&
                (now - _cachedFilesTime) < AutocompleteCacheTtl)
            {
                return _cachedWorkspaceFiles;
            }
        }

        var files = WorkspaceTools.EnumerateWorkspaceFiles(workspaceDir)
            .Take(2000)
            .Select(f => (Full: f, Rel: Path.GetRelativePath(workspaceDir, f).Replace('\\', '/')))
            .ToList();

        lock (_autocompleteCacheLock)
        {
            _cachedFilesWorkspace = workspaceDir;
            _cachedFilesTime = now;
            _cachedWorkspaceFiles = files;
        }
        return files;
    }

    [RelayCommand]
    private void ApplySuggestion(AutocompleteSuggestion suggestion)
    {
        var idx = PromptText.LastIndexOfAny([' ', '\n', '\r']);
        PromptText = idx >= 0
            ? PromptText[..(idx + 1)] + suggestion.InsertValue + " "
            : suggestion.InsertValue + " ";

        if (suggestion.Kind == "@" && !string.IsNullOrWhiteSpace(suggestion.FullPath))
        {
            AttachFile(suggestion.FullPath);
        }
        IsAutocompleteOpen = false;
    }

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

        var workspaceRoot = targetConversation.WorktreePath ?? SelectedProject?.LocalPath ?? string.Empty;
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
        if (SelectedProject is null && string.IsNullOrWhiteSpace(_activeConversation.WorktreePath)) return;
        var workspaceDir = ResolveActiveWorkspaceDir();
        try
        {
            var (ok, msg) = await _git.RevertFileAsync(workspaceDir, SelectedDiffFile.RelativePath);
            ShowToast(msg, ok ? "success" : "error");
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

    // ==================== Providers Settings Commands ====================

    private void PersistProviderEditor(ProviderEditorViewModel editor, bool showToast)
    {
        var p = editor.Config;
        p.Name = string.IsNullOrWhiteSpace(editor.Name) ? p.Kind.ToString() : editor.Name.Trim();
        p.Kind = editor.Kind;
        p.BaseUrl = editor.BaseUrl.Trim();
        p.OrganizationId = editor.OrganizationId.Trim();
        p.DefaultModel = editor.DefaultModel.Trim();
        p.Enabled = editor.Enabled;

        if (!string.IsNullOrWhiteSpace(editor.ApiKeyInput))
        {
            p.EncryptedApiKey = DpapiSecretStore.Encrypt(editor.ApiKeyInput.Trim());
            editor.ApiKeyInput = string.Empty;
        }

        _store.SaveProviders(_providers);
        editor.NotifyKeyUpdated();
        editor.StatusText = p.HasApiKey ? "Saved (DPAPI encrypted)" : "Saved";
        editor.StatusColorHex = "#34d399";
        // Jangan rebuild ProviderEditors agar instance yang terikat di UI tidak di-detach
        SyncAccountProviderToggleStates();
        RefreshAvailableModels();
        if (p.Kind == ProviderKind.GitHubModels && p.HasApiKey)
        {
            FireAndForget(RefreshCopilotQuotaAsync(force: true), nameof(RefreshCopilotQuotaAsync));
        }
        if (showToast)
        {
            ShowToast($"Saved provider '{p.Name}'.", "success");
        }
    }

    [RelayCommand]
    private void SaveProvider(ProviderEditorViewModel editor)
        => PersistProviderEditor(editor, showToast: true);

    [RelayCommand]
    private void ClearProviderKey(ProviderEditorViewModel editor)
    {
        editor.Config.EncryptedApiKey = string.Empty;
        editor.ApiKeyInput = string.Empty;
        _store.SaveProviders(_providers);
        editor.NotifyKeyUpdated();
        editor.StatusText = "Key cleared";
        editor.StatusColorHex = "#fbbf24";
        ShowToast($"Cleared API key for '{editor.Name}'.", "info");
    }

    [RelayCommand]
    private async Task TestProviderAsync(ProviderEditorViewModel editor)
    {
        PersistProviderEditor(editor, showToast: false);
        editor.IsBusy = true;
        editor.StatusText = "Testing...";
        editor.StatusColorHex = "#60a5fa";
        try
        {
            var (ok, msg) = await _router.TestConnectionAsync(editor.Config);
            editor.StatusText = msg;
            editor.StatusColorHex = ok ? "#34d399" : "#f87171";
            ShowToast($"{editor.Name}: {msg}", ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("Providers", $"Connection test failed for '{editor.Name}'", ex);
            editor.StatusText = ex.Message;
            editor.StatusColorHex = "#f87171";
            ShowToast($"{editor.Name}: {ex.Message}", "error");
        }
        finally
        {
            editor.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshProviderModelsAsync(ProviderEditorViewModel editor)
    {
        PersistProviderEditor(editor, showToast: false);
        editor.IsBusy = true;
        editor.StatusText = "Fetching models...";
        try
        {
            var models = await _router.RefreshModelsAsync(editor.Config);
            _store.SaveProviders(_providers);
            editor.NotifyKeyUpdated();
            editor.StatusText = $"Synced {models.Count} models";
            editor.StatusColorHex = "#34d399";
            RefreshAvailableModels();
            ShowToast($"Synced {models.Count} models from {editor.Name}.", "success");
        }
        catch (Exception ex)
        {
            editor.StatusText = ex.Message;
            editor.StatusColorHex = "#f87171";
            ShowToast($"Model sync failed: {ex.Message}", "error");
        }
        finally
        {
            editor.IsBusy = false;
        }
    }

    [RelayCommand]
    private void AddCustomProvider()
    {
        var p = new ProviderConfig
        {
            Id = $"custom-{Guid.NewGuid().ToString("N")[..6]}",
            Name = "Custom API",
            Kind = ProviderKind.CustomOpenAi,
            BaseUrl = "http://localhost:11434/v1",
            DefaultModel = "model-name",
            Enabled = true,
            CachedModels =
            [
                new ModelDescriptor
                {
                    Id = "model-name",
                    DisplayName = "Custom Model",
                    ProviderKind = ProviderKind.CustomOpenAi,
                    ContextWindow = 128_000,
                    SupportsTools = true
                }
            ]
        };
        _providers.Add(p);
        _store.SaveProviders(_providers);
        RebuildProviderCollections();
        ShowToast("Added new Custom OpenAI-compatible provider.", "success");
    }

    [RelayCommand]
    private void DeleteProvider(ProviderEditorViewModel editor)
    {
        AskConfirm("Delete Provider", $"Remove '{editor.Name}' and its stored API key?", () =>
        {
            _providers.Remove(editor.Config);
            _store.SaveProviders(_providers);
            RebuildProviderCollections();
            ShowToast($"Deleted '{editor.Name}'.", "info");
        });
    }

    // ==================== General Settings & Usage ====================

    [RelayCommand]
    private void SaveGeneralSettings()
    {
        _settings.DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? "AKZ" : DisplayName.Trim();
        _settings.FontFamily = AppFontCatalog.NormalizeFamilyName(SelectedFontOption?.FamilyName);
        Services.AppFontManager.ApplyFont(_settings.FontFamily);
        _settings.ChatFontSize = AppFontCatalog.NormalizeChatFontSize(ChatFontSize);
        Services.AppFontManager.ApplyChatFontSize(_settings.ChatFontSize);
        _settings.IconColorMode = IconColorModeCatalog.Normalize(SelectedIconColorModeOption?.Mode ?? IconColorMode.Default);
        Services.AppIconThemeManager.ApplyMode(_settings.IconColorMode);
        _settings.PreferredIdeCommand = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        Services.AppAnimationPolicy.ForceSmoothAnimations = ForceSmoothAnimations;
        _settings.ReducedMotion = ReducedMotion;
        _settings.AutoCheckUpdates = AutoCheckUpdates;
        _settings.AutoGenerateTitles = AutoGenerateTitles;
        _settings.EnableDesktopNotifications = EnableDesktopNotifications;
        _settings.EnableNotificationSound = EnableNotificationSound;
        _settings.NotifyOnlyWhenUnfocused = NotifyOnlyWhenUnfocused;
        _settings.NotificationSoundId = NotificationSoundCatalog.NormalizeId(SelectedNotificationSoundOption?.Id);
        _settings.NotificationVolume = Math.Clamp(NotificationVolume, 0, 100);
        _settings.CustomNotificationSoundFileName = CustomNotificationSoundFileName ?? string.Empty;
        _settings.MaxAgentSteps = Math.Clamp(MaxAgentSteps, 1, 30);
        _settings.SystemPromptOverride = SystemPromptOverride;
        _store.SaveSettings(_settings);
        OnPropertyChanged(nameof(GreetingText));
        ShowToast("Settings saved.", "success");
    }

    [RelayCommand]
    private void TestDesktopNotification()
    {
        DesktopNotificationRequested?.Invoke(
            "KryonDesk — Test Notification",
            "Windows native notification and custom sound are working.",
            DesktopNotificationKind.Test,
            true);
        ShowToast("Sent test Windows notification.", "info");
    }

    [RelayCommand]
    private void RequestExportBackup()
    {
        if (string.IsNullOrEmpty(BackupPassphrase) || BackupPassphrase.Length < KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength)
        {
            ShowToast($"Backup passphrase must be at least {KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength} characters.", "warn");
            return;
        }
        if (!string.Equals(BackupPassphrase, BackupPassphraseConfirm, StringComparison.Ordinal))
        {
            ShowToast("Backup passphrase confirmation does not match.", "warn");
            return;
        }
        ExportBackupRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestRestoreBackup()
    {
        if (string.IsNullOrEmpty(BackupPassphrase) || BackupPassphrase.Length < KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength)
        {
            ShowToast($"Enter the backup passphrase (min {KryonDesk.Core.Security.EncryptedBackupService.MinPassphraseLength} characters) before restoring.", "warn");
            return;
        }
        RestoreBackupRequested?.Invoke();
    }

    public void ExportEncryptedBackupToFile(string outputPath)
    {
        try
        {
            var result = KryonDesk.Core.Security.EncryptedBackupService.CreateBackup(_store.Paths, outputPath, BackupPassphrase);
            BackupPassphrase = string.Empty;
            BackupPassphraseConfirm = string.Empty;
            var sizeKb = Math.Max(1, result.ArchiveBytes / 1024);
            BackupStatusMessage = $"Backup created: {result.FileCount} files ({sizeKb:N0} KB, {result.PortableSecretsCount} encrypted secrets).";
            ShowToast("Encrypted portable backup created.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Backup", "Failed to create encrypted backup", ex);
            BackupStatusMessage = $"Export failed: {ex.Message}";
            ShowToast($"Backup export failed: {ex.Message}", "error");
        }
    }

    public void RestoreEncryptedBackupFromFile(string backupPath)
    {
        var passphrase = BackupPassphrase;
        AskConfirm(
            "Restore Encrypted Backup",
            "Overwrite portable settings, encrypted keys, automations, and conversations from this backup? A safety copy of current JSON configs will be saved to data/backups/.",
            () =>
            {
                try
                {
                    var result = KryonDesk.Core.Security.EncryptedBackupService.RestoreBackup(_store.Paths, backupPath, passphrase);
                    BackupPassphrase = string.Empty;
                    BackupPassphraseConfirm = string.Empty;
                    ReloadWorkspaceAfterRestore();
                    BackupStatusMessage = $"Restored {result.RestoredFileCount} files ({result.ReEncryptedSecretsCount} secrets re-encrypted with local DPAPI).";
                    ShowToast("Encrypted backup restored successfully.", "success");
                }
                catch (Exception ex)
                {
                    _log.Error("Backup", "Failed to restore encrypted backup", ex);
                    BackupStatusMessage = $"Restore failed: {ex.Message}";
                    ShowToast($"Backup restore failed: {ex.Message}", "error");
                }
            });
    }

    private void ReloadWorkspaceAfterRestore()
    {
        _settings = _store.LoadSettings();
        _providers = _store.LoadProviders();
        _accounts = _store.LoadAccounts(_providers);
        _projects = _store.LoadProjects();
        _sshHosts = _store.LoadSshHosts();
        _conversations = _store.LoadConversations();
        _automations = _store.LoadAutomations();
        _plugins = _store.LoadPlugins();

        ApplySettingsToVm();
        RebuildAccountCollections();
        RebuildProviderCollections();
        _activeConversation = _conversations.OrderByDescending(c => c.UpdatedAt).FirstOrDefault()
                              ?? CreateFreshConversation(project: null);
        RebuildSidebarCollections();
        ReloadAuxCollections();
        InitializeConnectors();
        RefreshUsageSummary();
        LoadConversationIntoView(_activeConversation);
    }

    [RelayCommand]
    private void PreviewNotificationSound()
    {
        _settings.NotificationSoundId = NotificationSoundCatalog.NormalizeId(SelectedNotificationSoundOption?.Id);
        _settings.NotificationVolume = Math.Clamp(NotificationVolume, 0, 100);
        PreviewNotificationSoundRequested?.Invoke();
    }

    public void ImportCustomNotificationSound(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            ShowToast("Selected WAV file does not exist.", "warn");
            return;
        }

        try
        {
            var info = new FileInfo(sourceFilePath);
            if (info.Length is < 44 or > WavAudioProcessor.MaxCustomWavBytes)
            {
                ShowToast("Custom WAV must be between 44 bytes and 5 MB.", "warn");
                return;
            }

            var bytes = File.ReadAllBytes(sourceFilePath);
            if (!WavAudioProcessor.IsValidWavHeader(bytes))
            {
                ShowToast("Selected file is not a valid RIFF WAV audio file.", "error");
                return;
            }

            Directory.CreateDirectory(_store.Paths.SoundsDirectory);
            const string destFileName = "custom-notification.wav";
            var destPath = Path.Combine(_store.Paths.SoundsDirectory, destFileName);
            File.WriteAllBytes(destPath, bytes);

            CustomNotificationSoundFileName = destFileName;
            _settings.CustomNotificationSoundFileName = destFileName;
            _settings.NotificationSoundId = NotificationSoundCatalog.CustomSoundId;
            _suppressNotificationPersist = true;
            try
            {
                SelectedNotificationSoundOption = AvailableNotificationSounds.FirstOrDefault(s =>
                    s.Id == NotificationSoundCatalog.CustomSoundId);
            }
            finally
            {
                _suppressNotificationPersist = false;
            }

            _store.SaveSettings(_settings);
            ShowToast($"Imported custom sound '{Path.GetFileName(sourceFilePath)}'.", "success");
            PreviewNotificationSoundRequested?.Invoke();
        }
        catch (Exception ex)
        {
            _log.Error("Notifications", "Failed to import custom WAV sound", ex);
            ShowToast($"Failed to import WAV: {ex.Message}", "error");
        }
    }

    private void RefreshUsageSummary()
    {
        var accountBasedProviderIds = new HashSet<string>(
            _providers.Where(p => p.IsAccountBased).Select(p => p.Id),
            StringComparer.OrdinalIgnoreCase);

        bool IsAccountBasedUsageEntry(UsageEntry entry)
        {
            if (accountBasedProviderIds.Contains(entry.ProviderId))
            {
                return true;
            }

            var pid = entry.ProviderId ?? string.Empty;
            var pname = entry.ProviderName ?? string.Empty;
            return pid.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                || pid.Contains("copilot", StringComparison.OrdinalIgnoreCase)
                || pid.Contains("github-models", StringComparison.OrdinalIgnoreCase)
                || pname.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)
                || pname.Contains("GitHub Copilot", StringComparison.OrdinalIgnoreCase);
        }

        var usage = _store.LoadUsage();
        var byokEntries = usage.Entries
            .Where(e => !IsAccountBasedUsageEntry(e))
            .OrderByDescending(x => x.LastUsedAt)
            .ToList();

        var activeCurrency = CurrencyCatalog.Resolve(_settings.DisplayCurrencyCode);
        var activeRates = _settings.CurrencyRatesPerUsd;
        Services.AppCurrencyManager.Apply(activeCurrency.Code, activeRates);
        UsageCostHeaderText = $"Est. Cost ({activeCurrency.Code})";
        MonthlyBudgetInputLabel = $"Monthly Limit ({activeCurrency.Code}, 0 = off)";
        var currentRate = CurrencyCatalog.GetRatePerUsd(activeCurrency.Code, activeRates);
        var rateSource = activeCurrency.Code.Equals("USD", StringComparison.OrdinalIgnoreCase)
            ? "Base currency"
            : _settings.CurrencyRatesUpdatedAt.HasValue
                ? $"1 USD = {currentRate:N2} {activeCurrency.Code} · updated {_settings.CurrencyRatesUpdatedAt.Value.ToLocalTime():MMM d, HH:mm}"
                : $"1 USD ≈ {currentRate:N2} {activeCurrency.Code} (built-in estimate)";
        CurrencyRateStatusText = rateSource;

        UsageEntries.Clear();
        DisplayUsageEntries.Clear();
        foreach (var e in byokEntries)
        {
            UsageEntries.Add(e);
            DisplayUsageEntries.Add(new UsageEntryDisplayViewModel
            {
                ModelId = e.ModelId,
                ProviderName = e.ProviderName,
                MetaText = $"{e.Requests:N0} req · {e.TotalTokens:N0} tok",
                CostText = CurrencyCatalog.FormatCost(e.EstimatedCostUsd, activeCurrency.Code, activeRates)
            });
        }

        TotalUsageRequests = byokEntries.Sum(e => (long)e.Requests);
        TotalUsageTokens = byokEntries.Sum(e => e.TotalTokens);
        TotalUsageCostText = CurrencyCatalog.FormatCost(byokEntries.Sum(e => e.EstimatedCostUsd), activeCurrency.Code, activeRates);

        var analytics = ByokBudgetAnalyticsHelper.ComputeAnalytics(
            usage,
            _conversations,
            _projects,
            _providers,
            _settings.MonthlyByokBudgetUsd,
            _settings.BudgetAlertThresholdPercent,
            currencyCode: activeCurrency.Code,
            exchangeRates: activeRates);

        ProjectCostBreakdowns.Clear();
        var totalAllProjectsCost = analytics.Projects.Sum(p => p.TotalCostUsd);
        foreach (var proj in analytics.Projects)
        {
            var sharePct = totalAllProjectsCost > 0
                ? (proj.TotalCostUsd / totalAllProjectsCost) * 100.0
                : 0.0;
            ProjectCostBreakdowns.Add(new ProjectCostBreakdownViewModel
            {
                ProjectName = proj.ProjectName,
                RequestsText = $"{proj.Requests:N0} req",
                TokensText = $"{proj.TotalTokens:N0} tok",
                TotalCostText = CurrencyCatalog.FormatCost(proj.TotalCostUsd, activeCurrency.Code, activeRates),
                MonthlyCostText = $"This month: {CurrencyCatalog.FormatCost(proj.CurrentMonthCostUsd, activeCurrency.Code, activeRates)}",
                ShareRatio = proj.ShareRatio * 100.0,
                SharePercentText = totalAllProjectsCost > 0 ? $"{sharePct:0.0}%" : "-"
            });
        }
        OnPropertyChanged(nameof(HasProjectCostBreakdowns));

        var budget = analytics.Budget;
        CurrentMonthByokCostText = CurrencyCatalog.FormatCost(budget.CurrentMonthCostUsd, activeCurrency.Code, activeRates);
        HasMonthlyBudgetConfigured = budget.Status != ByokBudgetStatus.Disabled;
        BudgetStatusText = budget.HeadlineText;
        BudgetDetailText = budget.DetailText;
        BudgetProgressValue = budget.ProgressRatio * 100.0;

        (BudgetBarBrush, BudgetBadgeForeground, BudgetBadgeBackground) = budget.Status switch
        {
            ByokBudgetStatus.Exceeded => ("#f87171", "#f87171", "#3b171b"),
            ByokBudgetStatus.Warning => ("#fbbf24", "#fbbf24", "#352912"),
            ByokBudgetStatus.Normal => ("#34d399", "#34d399", "#132c22"),
            _ => ("#3b82f6", "#9a9aa6", "#1f1f28")
        };

        IsBudgetAlertActive = budget.Status is ByokBudgetStatus.Warning or ByokBudgetStatus.Exceeded;
        BudgetAlertBannerText = budget.DetailText;

        if (IsBudgetAlertActive)
        {
            var alertKey = $"{budget.CurrentMonthKey}:{budget.Status}:{budget.MonthlyBudgetUsd:0.##}:{budget.AlertThresholdPercent}";
            if (!string.Equals(_lastNotifiedBudgetAlertKey, alertKey, StringComparison.Ordinal))
            {
                _lastNotifiedBudgetAlertKey = alertKey;
                var toastKind = budget.Status == ByokBudgetStatus.Exceeded ? "error" : "warn";
                ShowToast(budget.DetailText, toastKind);
                DesktopNotificationRequested?.Invoke(
                    budget.Status == ByokBudgetStatus.Exceeded ? "KryonDesk — Monthly Budget Exceeded" : "KryonDesk — Budget Alert",
                    budget.DetailText,
                    DesktopNotificationKind.ApprovalRequired,
                    false);
            }
        }

        HoverUsageItems.Clear();
        var maxTokens = Math.Max(1L, byokEntries.GroupBy(e => e.ProviderId).Select(g => g.Sum(x => x.TotalTokens)).DefaultIfEmpty(0).Max());
        foreach (var provider in _providers.Where(p => p.Enabled && !p.IsAccountBased))
        {
            var providerEntries = byokEntries.Where(e => e.ProviderId.Equals(provider.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var reqs = providerEntries.Sum(e => (long)e.Requests);
            var toks = providerEntries.Sum(e => e.TotalTokens);
            var cost = providerEntries.Sum(e => e.EstimatedCostUsd);
            HoverUsageItems.Add(new ProviderUsageHoverItem
            {
                ProviderName = provider.Name,
                RequestsText = $"{reqs:N0} req",
                TokensText = $"{toks:N0} tok",
                CostText = CurrencyCatalog.FormatCost(cost, activeCurrency.Code, activeRates),
                UsageRatio = toks <= 0 ? 0 : Math.Clamp((double)toks / maxTokens, 0.04, 1.0)
            });
        }

        OnPropertyChanged(nameof(HasByokUsageProviders));
        OnPropertyChanged(nameof(HasByokUsageSummary));
    }

    [RelayCommand]
    private async Task RefreshCurrencyRatesAsync()
    {
        if (IsRefreshingCurrencyRates) return;
        IsRefreshingCurrencyRates = true;
        try
        {
            var rates = await CurrencyCatalog.FetchLiveRatesAsync(AutomationWebhookHttp);
            _settings.CurrencyRatesPerUsd = rates;
            _settings.CurrencyRatesUpdatedAt = DateTimeOffset.UtcNow;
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
            ShowToast("Updated live exchange rates (USD reference).", "success");
        }
        catch (Exception ex)
        {
            _log.Warn("Currency", $"Failed to fetch live currency rates: {ex.Message}");
            ShowToast($"Could not refresh exchange rates: {ex.Message}", "warn");
        }
        finally
        {
            IsRefreshingCurrencyRates = false;
        }
    }

    [RelayCommand]
    private void SaveByokBudget()
    {
        var activeCode = CurrencyCatalog.NormalizeCode(_settings.DisplayCurrencyCode);
        var activeRates = _settings.CurrencyRatesPerUsd;
        var def = CurrencyCatalog.Resolve(activeCode);
        var raw = (MonthlyByokBudgetText ?? string.Empty).Trim()
            .Replace(def.Symbol.Trim(), string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("$", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        double parsedLocalBudget = 0;
        if (!string.IsNullOrWhiteSpace(raw) &&
            (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsedLocalBudget) ||
             parsedLocalBudget < 0 ||
             double.IsNaN(parsedLocalBudget) ||
             double.IsInfinity(parsedLocalBudget)))
        {
            ShowToast($"Enter a valid non-negative {activeCode} budget (or 0 to disable).", "warn");
            return;
        }

        var usdBudget = parsedLocalBudget > 0
            ? CurrencyCatalog.ConvertToUsd(parsedLocalBudget, activeCode, activeRates)
            : 0.0;

        var clampedThreshold = Math.Clamp(BudgetAlertThresholdPercent, 10, 100);
        BudgetAlertThresholdPercent = clampedThreshold;
        _settings.MonthlyByokBudgetUsd = usdBudget;
        _settings.BudgetAlertThresholdPercent = clampedThreshold;
        MonthlyByokBudgetText = CurrencyCatalog.FormatEditableBudgetInput(usdBudget, activeCode, activeRates);
        _lastNotifiedBudgetAlertKey = string.Empty;
        _store.SaveSettings(_settings);
        RefreshUsageSummary();
        ShowToast(usdBudget > 0
            ? $"Monthly BYOK budget set to {CurrencyCatalog.FormatCost(usdBudget, activeCode, activeRates, compactBudget: true)} (alert at {clampedThreshold}%)."
            : "Monthly BYOK budget alert disabled.", "success");
    }

    [RelayCommand]
    private void ResetUsageStats()
    {
        AskConfirm("Reset Usage Stats", "Clear local token & cost usage history?", () =>
        {
            _store.SaveUsage(new UsageSummary());
            RefreshUsageSummary();
            ShowToast("Usage stats reset.", "info");
        });
    }

    // ==================== SSH Hosts Commands ====================

    [RelayCommand]
    private void AddSshHost()
    {
        if (string.IsNullOrWhiteSpace(NewSshName) || string.IsNullOrWhiteSpace(NewSshHost))
        {
            ShowToast("SSH name and host are required.", "warn");
            return;
        }
        var cfg = new SshHostConfig
        {
            Name = NewSshName.Trim(),
            Host = NewSshHost.Trim(),
            Port = NewSshPort <= 0 ? 22 : NewSshPort,
            Username = NewSshUser.Trim(),
            IdentityFile = NewSshKeyFile.Trim(),
            DefaultRemotePath = string.IsNullOrWhiteSpace(NewSshRemotePath) ? "~" : NewSshRemotePath.Trim()
        };
        _sshHosts.Add(cfg);
        _store.SaveSshHosts(_sshHosts);
        if (!_projects.Any(p => p.HostMode == HostMode.Ssh && p.SshHostId == cfg.Id))
        {
            _projects.Add(new ProjectItem
            {
                Name = cfg.Name,
                LocalPath = cfg.DefaultRemotePath,
                HostMode = HostMode.Ssh,
                SshHostId = cfg.Id,
                LastOpenedAt = DateTimeOffset.UtcNow
            });
            _store.SaveProjects(_projects);
        }
        NewSshName = NewSshHost = NewSshUser = NewSshKeyFile = string.Empty;
        NewSshPort = 22;
        NewSshRemotePath = "~";
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Added SSH host '{cfg.Name}'.", "success");
    }

    [RelayCommand]
    private void DeleteSshHost(SshHostConfig host)
    {
        _sshHosts.Remove(host);
        _store.SaveSshHosts(_sshHosts);
        var removedProjects = _projects.RemoveAll(p => p.HostMode == HostMode.Ssh && p.SshHostId == host.Id);
        if (removedProjects > 0)
        {
            _store.SaveProjects(_projects);
            if (SelectedProject is not null && SelectedProject.SshHostId == host.Id)
            {
                SelectedProject = null;
            }
        }
        if (SelectedSshHost?.Id == host.Id) SelectLocalHost();
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Removed SSH host '{host.Name}'.", "info");
    }

    // ==================== Automations Commands ====================

    public IReadOnlyList<AutomationTask> GetAutomationsSnapshot()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return [.. _automations];
        }

        return Dispatcher.UIThread.InvokeAsync(() => (IReadOnlyList<AutomationTask>)[.. _automations])
            .GetAwaiter()
            .GetResult();
    }

    [RelayCommand]
    private void AddAutomation()
    {
        if (string.IsNullOrWhiteSpace(AutoName) || string.IsNullOrWhiteSpace(AutoPrompt))
        {
            ShowToast("Automation name and prompt are required.", "warn");
            return;
        }
        var cron = AutoCronExpression.Trim();
        if (!string.IsNullOrEmpty(cron) &&
            !KryonDesk.Core.Automations.AutomationSchedulerService.TryParseCron(cron, out _, out var cronErr))
        {
            ShowToast($"Invalid cron expression: {cronErr}", "warn");
            return;
        }

        if (AutoNotificationKind == AutomationNotificationKind.Telegram &&
            !KryonDesk.Core.Automations.ExternalWebhookNotifier.ValidateTelegramConfig(AutoTelegramBotToken, AutoTelegramChatId, out var tgErr))
        {
            ShowToast(tgErr, "warn");
            return;
        }
        if (AutoNotificationKind is AutomationNotificationKind.Discord or AutomationNotificationKind.CustomWebhook &&
            !KryonDesk.Core.Automations.ExternalWebhookNotifier.ValidateHttpsWebhookUrl(AutoWebhookUrl, out _, out var urlErr))
        {
            ShowToast(urlErr, "warn");
            return;
        }

        var task = new AutomationTask
        {
            Name = AutoName.Trim(),
            IntervalMinutes = Math.Max(1, AutoIntervalMinutes),
            CronExpression = cron,
            ScheduleExpression = !string.IsNullOrEmpty(cron)
                ? $"Cron: {cron}"
                : $"Every {Math.Max(1, AutoIntervalMinutes)} min",
            Prompt = AutoPrompt.Trim(),
            ProjectId = SelectedProject?.Id,
            ProviderId = SelectedProvider?.Id,
            ModelId = SelectedModel?.Id,
            PermissionMode = SelectedPermissionMode,
            NotificationKind = AutoNotificationKind,
            WebhookUrl = AutoNotificationKind is AutomationNotificationKind.Discord or AutomationNotificationKind.CustomWebhook
                ? AutoWebhookUrl.Trim()
                : string.Empty,
            TelegramBotToken = AutoNotificationKind == AutomationNotificationKind.Telegram
                ? AutoTelegramBotToken.Trim()
                : string.Empty,
            TelegramChatId = AutoNotificationKind == AutomationNotificationKind.Telegram
                ? AutoTelegramChatId.Trim()
                : string.Empty,
            NotifyOnFailureOnly = AutoNotifyOnFailureOnly,
            Enabled = true
        };
        _automations.Add(task);
        _store.SaveAutomations(_automations);
        AutoName = AutoPrompt = AutoCronExpression = AutoWebhookUrl = AutoTelegramBotToken = AutoTelegramChatId = string.Empty;
        AutoNotificationKind = AutomationNotificationKind.None;
        AutoNotifyOnFailureOnly = false;
        AutoIntervalMinutes = 60;
        ReloadAuxCollections();
        SelectedAutomation = task;
        ShowToast($"Created automation '{task.Name}'.", "success");
    }

    [RelayCommand]
    private async Task TestDraftAutomationNotificationAsync()
    {
        if (AutoNotificationKind == AutomationNotificationKind.None)
        {
            ShowToast("Select a notification channel first.", "warn");
            return;
        }

        var draft = new AutomationTask
        {
            Name = string.IsNullOrWhiteSpace(AutoName) ? "Test Automation" : AutoName.Trim(),
            NotificationKind = AutoNotificationKind,
            WebhookUrl = AutoWebhookUrl.Trim(),
            TelegramBotToken = AutoTelegramBotToken.Trim(),
            TelegramChatId = AutoTelegramChatId.Trim(),
            NotifyOnFailureOnly = false
        };
        var sampleLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1.2),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            Summary = "Test notification from KryonDesk Automations."
        };
        var (sent, status) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(AutomationWebhookHttp, draft, sampleLog);
        ShowToast(status, sent ? "success" : "warn");
    }

    [RelayCommand]
    private async Task TestTaskNotificationAsync(AutomationTask task)
    {
        if (task.NotificationKind == AutomationNotificationKind.None)
        {
            ShowToast("No external notification configured on this task.", "info");
            return;
        }
        var sampleLog = new AutomationRunLog
        {
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-1.0),
            FinishedAt = DateTimeOffset.UtcNow,
            Succeeded = true,
            Summary = "Test notification triggered manually from KryonDesk."
        };
        var clone = new AutomationTask
        {
            Name = task.Name,
            NotificationKind = task.NotificationKind,
            WebhookUrl = task.WebhookUrl,
            TelegramBotToken = task.TelegramBotToken,
            TelegramChatId = task.TelegramChatId,
            NotifyOnFailureOnly = false
        };
        var (sent, status) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(AutomationWebhookHttp, clone, sampleLog);
        ShowToast($"{task.Name}: {status}", sent ? "success" : "warn");
    }

    [RelayCommand]
    private void ClearAutomationHistory(AutomationTask task)
    {
        task.RunLogs.Clear();
        _store.SaveAutomations(_automations);
        ReloadAuxCollections();
        ShowToast($"Cleared run history for '{task.Name}'.", "info");
    }

    [RelayCommand]
    private void ToggleAutomation(AutomationTask task)
    {
        task.Enabled = !task.Enabled;
        _store.SaveAutomations(_automations);
        OnPropertyChanged(nameof(EnabledAutomationsCount));
    }

    [RelayCommand]
    private void DeleteAutomation(AutomationTask task)
    {
        _automations.Remove(task);
        _store.SaveAutomations(_automations);
        if (SelectedAutomation?.Id == task.Id) SelectedAutomation = null;
        ReloadAuxCollections();
    }

    [RelayCommand]
    private Task RunAutomationNowAsync(AutomationTask task) => RunAutomationBackgroundAsync(task, CancellationToken.None);

    public async Task RunAutomationBackgroundAsync(AutomationTask task, CancellationToken ct)
    {
        // Ambil snapshot seluruh koleksi UI di UI thread agar tidak memicu InvalidOperationException lintas thread
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var provider = _providers.FirstOrDefault(p => p.Id == task.ProviderId) ?? SelectedProvider;
            var modelId = task.ModelId ?? provider?.DefaultModel;
            var proj = task.ProjectId is null ? null : _projects.FirstOrDefault(p => p.Id == task.ProjectId);
            return (
                Provider: provider,
                ModelId: modelId,
                ProjectId: proj?.Id,
                ProjectName: proj?.Name,
                WorkspaceRoot: proj?.LocalPath ?? string.Empty,
                EnabledPlugins: (List<McpPluginConfig>)[.. _plugins.Where(p => p.Enabled)],
                EnabledConnectors: GetActiveConnectorsSnapshot()
            );
        });

        if (snapshot.Provider is null || string.IsNullOrWhiteSpace(snapshot.ModelId))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                task.LastStatus = "Skipped (no provider/model)";
                task.LastRunAt = DateTimeOffset.UtcNow;
                _store.SaveAutomations(_automations);
                ReloadAuxCollections();
            });
            return;
        }

        var logEntry = new AutomationRunLog { StartedAt = DateTimeOffset.UtcNow };
        var status = string.Empty;
        try
        {
            var msg = await _orchestrator.RunTurnAsync(new AgentRunContext
            {
                Provider = snapshot.Provider,
                ModelId = snapshot.ModelId,
                ProjectId = snapshot.ProjectId,
                ProjectName = snapshot.ProjectName,
                History = [new ChatMessage { Role = "user", Content = task.Prompt }],
                WorkspaceRoot = snapshot.WorkspaceRoot,
                PermissionMode = task.PermissionMode,
                EnabledPlugins = snapshot.EnabledPlugins,
                EnabledConnectors = snapshot.EnabledConnectors,
                MaxSteps = 8
            }, ct);
            logEntry.Succeeded = true;
            logEntry.Summary = msg.Content.Length > 240 ? msg.Content[..240] + "..." : msg.Content;
            status = "Succeeded";
        }
        catch (Exception ex)
        {
            logEntry.Succeeded = false;
            logEntry.Summary = ex.Message;
            status = $"Failed: {ex.Message}";
        }
        finally
        {
            logEntry.FinishedAt = DateTimeOffset.UtcNow;
            if (task.NotificationKind != AutomationNotificationKind.None)
            {
                var (_, deliveryStatus) = await KryonDesk.Core.Automations.ExternalWebhookNotifier.SendAsync(
                    AutomationWebhookHttp,
                    task,
                    logEntry,
                    ct);
                logEntry.NotificationStatus = deliveryStatus;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                task.LastStatus = status;
                task.LastRunAt = logEntry.FinishedAt;
                task.RunLogs.Insert(0, logEntry);
                if (task.RunLogs.Count > 20) task.RunLogs.RemoveAt(task.RunLogs.Count - 1);
                _store.SaveAutomations(_automations);
                ReloadAuxCollections();
                RefreshUsageSummary();
                ShowToast($"Automation '{task.Name}': {task.LastStatus}", logEntry.Succeeded ? "success" : "error");
            });
            DesktopNotificationRequested?.Invoke(
                $"Automation: {task.Name}",
                status,
                DesktopNotificationKind.AutomationCompleted,
                false);
        }
    }

    // ==================== Plugins (MCP) Commands ====================

    [RelayCommand]
    private void AddPlugin()
    {
        if (string.IsNullOrWhiteSpace(PluginName))
        {
            ShowToast("Plugin name is required.", "warn");
            return;
        }
        var transport = !string.IsNullOrWhiteSpace(PluginUrl) && string.IsNullOrWhiteSpace(PluginCommand)
            ? McpTransport.Http
            : PluginTransport;
        var plugin = new McpPluginConfig
        {
            Name = PluginName.Trim(),
            Description = PluginDesc.Trim(),
            Transport = transport,
            Command = PluginCommand.Trim(),
            Arguments = PluginArgs.Trim(),
            EndpointUrl = PluginUrl.Trim(),
            Enabled = true
        };
        _plugins.Add(plugin);
        _store.SavePlugins(_plugins);
        PluginName = PluginDesc = PluginCommand = PluginArgs = PluginUrl = string.Empty;
        ReloadAuxCollections();
        SelectedPlugin = plugin;
        ShowToast($"Added plugin '{plugin.Name}'.", "success");
    }

    [RelayCommand]
    private async Task TestPluginAsync(McpPluginConfig plugin)
    {
        plugin.LastStatus = "Testing...";
        try
        {
            var (ok, tools, status) = await _mcp.DiscoverToolsAsync(plugin);
            plugin.DiscoveredTools = tools;
            plugin.LastStatus = status;
            _store.SavePlugins(_plugins);
            ReloadAuxCollections();
            ShowToast($"{plugin.Name}: {status}", ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("MCP", $"Plugin discovery failed for '{plugin.Name}'", ex);
            plugin.LastStatus = $"Error: {ex.Message}";
            _store.SavePlugins(_plugins);
            ReloadAuxCollections();
            ShowToast($"{plugin.Name}: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void TogglePlugin(McpPluginConfig plugin)
    {
        plugin.Enabled = !plugin.Enabled;
        _store.SavePlugins(_plugins);
        OnPropertyChanged(nameof(EnabledPluginsCount));
    }

    [RelayCommand]
    private void DeletePlugin(McpPluginConfig plugin)
    {
        _plugins.Remove(plugin);
        _store.SavePlugins(_plugins);
        if (SelectedPlugin?.Id == plugin.Id) SelectedPlugin = null;
        ReloadAuxCollections();
    }

    // ==================== Updater ====================

    [RelayCommand]
    private async Task CheckForUpdatesAsync(bool silentIfUpToDate = false)
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatusText = "Checking GitHub Releases...";
        try
        {
            var info = await _updater.CheckForUpdatesAsync();
            _lastUpdateInfo = info;
            LatestVersionText = info.LatestVersion;
            IsUpdateAvailable = info.IsUpdateAvailable;
            UpdateStatusText = info.IsUpdateAvailable
                ? $"Update available: v{info.LatestVersion}"
                : $"You are on the latest version (v{AppVersion}).";

            if (info.IsUpdateAvailable || !silentIfUpToDate)
            {
                ShowToast(UpdateStatusText, info.IsUpdateAvailable ? "success" : "info");
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Check failed: {ex.Message}";
            if (!silentIfUpToDate) ShowToast(UpdateStatusText, "warn");
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAndRestartAsync()
    {
        if (_lastUpdateInfo is null || !_lastUpdateInfo.IsUpdateAvailable || IsInstallingUpdate) return;
        IsInstallingUpdate = true;
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => UpdateStatusText = msg));
            var (ok, message, scriptPath) = await _updater.DownloadAndPrepareUpdateAsync(_lastUpdateInfo, progress);
            if (!ok || scriptPath is null)
            {
                UpdateStatusText = message;
                ShowToast(message, "error");
                return;
            }

            Program.InstanceGuard?.ReleaseForRestart();
            GitHubUpdateService.LaunchUpdaterScript(scriptPath);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update failed: {ex.Message}";
            ShowToast(UpdateStatusText, "error");
        }
        finally
        {
            IsInstallingUpdate = false;
        }
    }

    // ==================== Modal Confirmation & Toasts ====================

    public void AskConfirm(string title, string message, Action onConfirm)
    {
        ConfirmTitle = title;
        ConfirmMessage = message;
        _confirmAction = onConfirm;
        IsConfirmOpen = true;
    }

    [RelayCommand]
    private void ExecuteConfirm()
    {
        IsConfirmOpen = false;
        var act = _confirmAction;
        _confirmAction = null;
        act?.Invoke();
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        IsConfirmOpen = false;
        _confirmAction = null;
    }

    public void ShowToast(string message, string kind = "info")
    {
        var toast = new ToastItem { Message = message, Kind = kind };
        Toasts.Add(toast);
        FireAndForget(AutoDismissToastAsync(toast), nameof(ShowToast));
    }

    private async Task AutoDismissToastAsync(ToastItem toast)
    {
        await Task.Delay(3800);
        await Dispatcher.UIThread.InvokeAsync(() => Toasts.Remove(toast));
    }

    [RelayCommand]
    private void DismissToast(ToastItem toast) => Toasts.Remove(toast);

    [RelayCommand]
    private void ClearLiveLogs()
    {
        _log.ClearBuffer();
        LiveLogs.Clear();
    }

    // ==================== GitHub Copilot CLI Portable & Quota (%) ====================

    [RelayCommand]
    private async Task RefreshCopilotStatusAsync()
    {
        if (_copilotBinary is null) return;
        try
        {
            var status = await _copilotBinary.DetectAsync();
            var inPath = status.IsInstalled && _copilotBinary.IsDirectoryInWindowsPath(status.ExecutablePath);
            var latestVersion = string.Empty;
            var updateAvailable = false;

            if (status.IsInstalled && status.IsPortable)
            {
                var (okRelease, releaseVer, _) = await _copilotBinary.CheckLatestReleaseVersionAsync();
                if (okRelease && !string.IsNullOrWhiteSpace(releaseVer))
                {
                    latestVersion = releaseVer;
                    updateAvailable = CopilotCliBinaryService.IsNewerVersion(releaseVer, status.Version);
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCopilotCliInstalled = status.IsInstalled;
                IsCopilotPortableInstalled = status.IsInstalled && status.IsPortable;
                IsCopilotInPath = inPath;
                CopilotLatestVersionText = latestVersion;
                IsCopilotUpdateAvailable = updateAvailable;
                var sourceLabel = string.IsNullOrWhiteSpace(status.SourceLabel)
                    ? (status.IsPortable ? "Portable (data/bin/copilot.exe)" : "System PATH")
                    : status.SourceLabel;
                CopilotCliStatusText = status.IsInstalled
                    ? (updateAvailable
                        ? $"copilot {status.Version} ({sourceLabel}) · v{latestVersion} available"
                        : $"copilot {status.Version} ({sourceLabel})")
                    : "GitHub Copilot CLI (copilot) not installed";
            });
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to refresh Copilot CLI status", ex);
        }
    }

    [RelayCommand]
    private Task InstallCopilotCliAsync() => InstallOrUpdateCopilotCliCoreAsync(isUpdate: false);

    [RelayCommand]
    private Task UpdateCopilotCliAsync() => InstallOrUpdateCopilotCliCoreAsync(isUpdate: true);

    private async Task InstallOrUpdateCopilotCliCoreAsync(bool isUpdate)
    {
        if (_copilotBinary is null || IsInstallingCopilotCli) return;
        IsInstallingCopilotCli = true;
        CopilotCliStatusText = isUpdate ? "Updating portable Copilot CLI..." : "Installing portable Copilot CLI...";
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => CopilotCliStatusText = msg));
            var (ok, message, status) = await _copilotBinary.InstallOrUpdatePortableAsync(progress);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCopilotCliInstalled = status.IsInstalled;
                IsCopilotPortableInstalled = status.IsInstalled && status.IsPortable;
                IsCopilotUpdateAvailable = false;
                var sourceLabel = string.IsNullOrWhiteSpace(status.SourceLabel)
                    ? "Portable (data/bin/copilot.exe)"
                    : status.SourceLabel;
                CopilotCliStatusText = status.IsInstalled
                    ? $"copilot {status.Version} ({sourceLabel})"
                    : message;
                ShowToast(message, ok ? "success" : "error");
            });
            if (ok)
            {
                await RefreshCopilotStatusAsync();
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CopilotCliStatusText = $"Install failed: {ex.Message}";
                ShowToast(CopilotCliStatusText, "error");
            });
        }
        finally
        {
            IsInstallingCopilotCli = false;
        }
    }

    [RelayCommand]
    private async Task AddCopilotToPathAsync()
    {
        if (_copilotBinary is null || IsAddingCopilotToPath) return;
        IsAddingCopilotToPath = true;
        try
        {
            var bin = await _copilotBinary.DetectAsync();
            if (!bin.IsInstalled)
            {
                ShowToast("Install GitHub Copilot CLI first before adding it to PATH.", "warn");
                return;
            }

            var (ok, msg) = _copilotBinary.AddToUserPath(bin.ExecutablePath);
            IsCopilotInPath = _copilotBinary.IsDirectoryInWindowsPath(bin.ExecutablePath);
            if (_agyBinary is not null && IsAgyCliInstalled)
            {
                IsAgyInPath = _agyBinary.IsDirectoryInWindowsPath(_settings.AgyExecutablePath);
            }
            ShowToast(msg, ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to add Copilot CLI to PATH", ex);
            ShowToast($"Failed to add Copilot CLI to PATH: {ex.Message}", "error");
        }
        finally
        {
            IsAddingCopilotToPath = false;
        }
    }

    public void OnHoverUsageTriggered()
    {
        FireAndForget(RefreshAgyQuotaAsync(force: false), nameof(RefreshAgyQuotaAsync));
        FireAndForget(RefreshCopilotQuotaAsync(force: false), nameof(RefreshCopilotQuotaAsync));
    }

    [RelayCommand]
    private Task RefreshCopilotQuotaAsync() => RefreshCopilotQuotaAsync(force: true);

    private async Task RefreshCopilotQuotaAsync(bool force)
    {
        if (_copilotQuota is null) return;
        if (!force && (IsRefreshingCopilotQuota || (DateTimeOffset.UtcNow - _lastQuotaRefresh).TotalSeconds < 20)) return;

        var version = Interlocked.Increment(ref _copilotQuotaVersion);
        var ghProvider = _providers.FirstOrDefault(p => p.Kind == ProviderKind.GitHubModels);
        var activeCopilot = _accounts.GetActiveCopilotAccount();
        if (ghProvider is null || activeCopilot is null || !activeCopilot.HasPat)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _copilotQuotaVersion) != version) return;
                IsRefreshingCopilotQuota = false;
                HasCopilotQuota = false;
                CopilotPlanLabel = "GitHub Copilot";
                CopilotCreditsSummary = activeCopilot is null
                    ? "Add a Copilot PAT account in Settings -> Accounts"
                    : "Configure Fine-Grained PAT";
                CopilotCreditsPercentText = "-";
                CopilotQuotaRatio = 0;
                CopilotCreditsProgressValue = 0;
                NotifyActiveAccountFooterChanged();
            });
            return;
        }

        var targetAccountId = activeCopilot.Id;
        IsRefreshingCopilotQuota = true;
        _lastQuotaRefresh = DateTimeOffset.UtcNow;
        try
        {
            var pat = _router.ResolveApiKey(ghProvider, targetAccountId);
            var quota = await _copilotQuota.TryFetchRealtimeQuotaAsync(pat);
            if (quota is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Abaikan respons terlambat jika permintaan lebih baru sudah jalan atau akun aktif berganti
                if (Volatile.Read(ref _copilotQuotaVersion) != version) return;
                var currentActive = _accounts.GetActiveCopilotAccount();
                if (currentActive is null || !currentActive.Id.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                HasCopilotQuota = quota.HasQuota;
                CopilotPlanLabel = quota.PlanLabel;
                CopilotCreditsSummary = quota.CreditsSummary;
                CopilotCreditsPercentText = quota.CreditsPercentText;
                CopilotCreditsProgressValue = quota.CreditsProgressValue;
                CopilotQuotaRatio = quota.CreditsRatio;
                CopilotCreditsDetail = quota.CreditsCountSummary;
                CopilotResetLabel = quota.ResetLabel;
                CopilotQuotaSource = quota.SourceLabel;

                var changed = false;
                if (!string.IsNullOrWhiteSpace(quota.AccountLogin) &&
                    !string.Equals(currentActive.AccountLogin, quota.AccountLogin, StringComparison.Ordinal))
                {
                    currentActive.AccountLogin = quota.AccountLogin;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(quota.PlanLabel) &&
                    !string.Equals(currentActive.PlanLabel, quota.PlanLabel, StringComparison.Ordinal))
                {
                    currentActive.PlanLabel = quota.PlanLabel;
                    changed = true;
                }
                if (changed)
                {
                    _store.SaveAccounts(_accounts);
                    RebuildAccountCollections();
                }
                else
                {
                    NotifyActiveAccountFooterChanged();
                }
            });
        }
        catch (Exception ex)
        {
            _log.Error("Copilot", "Failed to refresh Copilot quota", ex);
        }
        finally
        {
            if (Volatile.Read(ref _copilotQuotaVersion) == version)
            {
                IsRefreshingCopilotQuota = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _log.LogAdded -= _onLogAdded;

        StopGeneration();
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

        foreach (var msg in Messages)
        {
            msg.Dispose();
        }
        Messages.Clear();

        var atts = Attachments.ToList();
        Attachments.Clear();
        foreach (var att in atts)
        {
            att.Dispose();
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
