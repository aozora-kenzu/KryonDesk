using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.App.ViewModels;

public sealed partial class ToastItem : ObservableObject
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Message { get; set; } = string.Empty;
    public string Kind { get; set; } = "info"; // info | success | warn | error

    public string IconName => Kind switch
    {
        "success" => "check-circle",
        "warn" => "alert",
        "error" => "alert",
        _ => "info"
    };

    public string AccentHex => Kind switch
    {
        "success" => "#34d399",
        "warn" => "#fbbf24",
        "error" => "#f87171",
        _ => "#60a5fa"
    };

    public IBrush AccentBrush => SolidColorBrush.Parse(AccentHex);
}

// Helper bersama untuk badge warna tipe file (dipakai oleh daftar diff dan step timeline agent)
internal static class FileBadgeHelper
{
    public static (string BadgeText, IBrush BadgeBrush, string FallbackIconName) Resolve(string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".cs" => ("C#", SolidColorBrush.Parse("#34d399"), "file"),
            ".ts" or ".tsx" => ("TS", SolidColorBrush.Parse("#60a5fa"), "file"),
            ".js" or ".jsx" or ".mjs" or ".cjs" => ("JS", SolidColorBrush.Parse("#fbbf24"), "file"),
            ".py" => ("PY", SolidColorBrush.Parse("#60a5fa"), "file"),
            ".go" => ("GO", SolidColorBrush.Parse("#38bdf8"), "file"),
            ".rs" => ("RS", SolidColorBrush.Parse("#fb923c"), "file"),
            ".php" => ("PH", SolidColorBrush.Parse("#a78bfa"), "file"),
            ".json" => ("{}", SolidColorBrush.Parse("#fbbf24"), "file"),
            ".md" => ("MD", SolidColorBrush.Parse("#9a9aa6"), "file"),
            ".axaml" or ".xaml" or ".xml" or ".html" or ".htm" => ("<>", SolidColorBrush.Parse("#a78bfa"), "file"),
            ".css" or ".scss" or ".sass" => ("#", SolidColorBrush.Parse("#60a5fa"), "file"),
            ".sql" => ("DB", SolidColorBrush.Parse("#f472b6"), "file"),
            ".ps1" or ".sh" or ".bat" or ".cmd" => (">_", SolidColorBrush.Parse("#34d399"), "file"),
            ".yml" or ".yaml" or ".toml" => ("YM", SolidColorBrush.Parse("#f87171"), "file"),
            ".svg" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" => (string.Empty, SolidColorBrush.Parse("#a78bfa"), "image"),
            _ => (string.Empty, SolidColorBrush.Parse("#9a9aa6"), "file")
        };
    }
}

public sealed partial class AgentStepViewModel : ObservableObject
{
    public AgentStepItem Model { get; }

    [ObservableProperty] private AgentStepKind _kind;
    [ObservableProperty] private string _summary = string.Empty;
    [ObservableProperty] private string _targetPath = string.Empty;
    [ObservableProperty] private string _lineRange = string.Empty;
    [ObservableProperty] private int _addedLines;
    [ObservableProperty] private int _removedLines;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private AgentStepStatus _status;
    [ObservableProperty] private long _durationMs;
    [ObservableProperty] private bool _isExpanded;

    public bool HasLineStats => AddedLines > 0 || RemovedLines > 0;
    public string AddedText => AddedLines > 0 ? $"+{AddedLines}" : string.Empty;
    public string RemovedText => RemovedLines > 0 ? $"-{RemovedLines}" : string.Empty;
    public bool HasDetails => !string.IsNullOrWhiteSpace(Details);
    public string IconName => Kind switch
    {
        AgentStepKind.Read => "file",
        AgentStepKind.Edit => "file-edit",
        AgentStepKind.Search => "search",
        AgentStepKind.Command => "terminal",
        AgentStepKind.Git => "git-branch",
        AgentStepKind.Mcp => "plug",
        _ => "sparkles"
    };

    public string StatusColorHex => Status switch
    {
        AgentStepStatus.Completed => "#34d399",
        AgentStepStatus.Failed => "#f87171",
        AgentStepStatus.Denied => "#fbbf24",
        _ => "#60a5fa"
    };

    public IBrush StatusBrush => SolidColorBrush.Parse(StatusColorHex);
    public string StatusLabel => Status switch
    {
        AgentStepStatus.Completed => "Done",
        AgentStepStatus.Failed => "Failed",
        AgentStepStatus.Denied => "Denied",
        _ => "Running..."
    };
    public bool HasDuration => DurationMs > 0;
    public string DurationLabel => DurationMs <= 0
        ? string.Empty
        : (DurationMs < 1000 ? $"{DurationMs}ms" : $"{DurationMs / 1000.0:0.#}s");
    public string ExpandChevronIcon => IsExpanded ? "chevron-down" : "chevron-right";

    // Properti tampilan file bergaya Antigravity ("Analyzed C# MarkdownView.cs #L1-85")
    public bool HasFileDisplay => Kind is AgentStepKind.Read or AgentStepKind.Edit && !string.IsNullOrWhiteSpace(DisplayFileName);
    public string ActionVerb => Kind == AgentStepKind.Edit
        ? (Summary.StartsWith("Created", StringComparison.OrdinalIgnoreCase) ? "Created"
            : Summary.StartsWith("Deleted", StringComparison.OrdinalIgnoreCase) ? "Deleted" : "Edited")
        : (Status == AgentStepStatus.Running ? "Viewing" : "Analyzed");
    public string DisplayFileName
    {
        get
        {
            if (Kind is not (AgentStepKind.Read or AgentStepKind.Edit)) return string.Empty;

            var fromTarget = AgentActivityFormatter.ExtractSafeFileName(TargetPath);
            if (!string.IsNullOrWhiteSpace(fromTarget) && fromTarget.Contains('.'))
            {
                return fromTarget;
            }

            var fromTitle = AgentActivityFormatter.ExtractSafeFileName(AgentActivityFormatter.ExtractPathFromTitle(Summary));
            if (!string.IsNullOrWhiteSpace(fromTitle) && fromTitle.Contains('.'))
            {
                return fromTitle;
            }

            var parts = (Summary ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var fromSummary = AgentActivityFormatter.ExtractSafeFileName(parts[^1]);
                if (!string.IsNullOrWhiteSpace(fromSummary) && fromSummary.Contains('.'))
                {
                    return fromSummary;
                }
            }
            return string.Empty;
        }
    }
    public string FileBadgeText => FileBadgeHelper.Resolve(DisplayFileName).BadgeText;
    public IBrush FileBadgeBrush => FileBadgeHelper.Resolve(DisplayFileName).BadgeBrush;
    public bool HasFileBadgeText => !string.IsNullOrEmpty(FileBadgeText);
    public string FileFallbackIconName => FileBadgeHelper.Resolve(DisplayFileName).FallbackIconName;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandChevronIcon));

    public AgentStepViewModel(AgentStepItem model)
    {
        Model = model;
        Sync();
    }

    public void Sync()
    {
        Kind = Model.Kind;
        Summary = Model.Summary;
        TargetPath = Model.TargetPath;
        LineRange = Model.LineRange;
        AddedLines = Model.AddedLines;
        RemovedLines = Model.RemovedLines;
        Details = Model.Details;
        Status = Model.Status;
        DurationMs = Model.DurationMs;
        OnPropertyChanged(nameof(HasLineStats));
        OnPropertyChanged(nameof(AddedText));
        OnPropertyChanged(nameof(RemovedText));
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(IconName));
        OnPropertyChanged(nameof(StatusColorHex));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(DurationLabel));
        OnPropertyChanged(nameof(ExpandChevronIcon));
        OnPropertyChanged(nameof(HasFileDisplay));
        OnPropertyChanged(nameof(ActionVerb));
        OnPropertyChanged(nameof(DisplayFileName));
        OnPropertyChanged(nameof(FileBadgeText));
        OnPropertyChanged(nameof(FileBadgeBrush));
        OnPropertyChanged(nameof(HasFileBadgeText));
        OnPropertyChanged(nameof(FileFallbackIconName));
    }
}

public sealed class DiffLineViewModel
{
    public string Prefix { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string BackgroundHex { get; set; } = "Transparent";
    public string ForegroundHex { get; set; } = "#d4d4d8";
    public string EmphasisBackgroundHex { get; set; } = "Transparent";
    public List<DiffSpan> Spans { get; set; } = [];
    public List<KryonDesk.App.Controls.HighlightToken>? SyntaxTokens { get; set; }
    public IBrush BackgroundBrush => BackgroundHex == "Transparent" ? Brushes.Transparent : SolidColorBrush.Parse(BackgroundHex);
    public IBrush ForegroundBrush => SolidColorBrush.Parse(ForegroundHex);
}

// Segmen kronologis dalam satu balasan AI (narasi teks atau blok langkah kerja/tool yang bisa dilipat)
public sealed partial class AssistantSegmentViewModel : ObservableObject
{
    public AssistantSegment Model { get; }

    public bool IsText => Model.Kind == AssistantSegmentKind.Text;
    public bool IsActivity => Model.Kind == AssistantSegmentKind.Activity;
    public bool IsPlan => Model.Kind == AssistantSegmentKind.Plan;

    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private string _reasoning = string.Empty;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isReasoningExpanded;
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private string _liveActionText = "Working...";

    public System.Collections.ObjectModel.ObservableCollection<AgentStepViewModel> Steps { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<PlanStepViewModel> PlanSteps { get; } = [];
    internal Stopwatch? ActivityStopwatch { get; set; }

    public bool HasSteps => Steps.Count > 0;
    public int PlanDoneCount => PlanSteps.Count(p => p.Status == PlanStepStatus.Done);
    public int PlanTotalCount => PlanSteps.Count;
    public bool IsAllPlanStepsDone => PlanTotalCount > 0 && PlanDoneCount == PlanTotalCount;
    public bool HasPlanInProgress => PlanSteps.Any(p => p.Status == PlanStepStatus.InProgress);
    public bool HasPlanFailed => PlanSteps.Any(p => p.Status == PlanStepStatus.Failed);
    public bool ShowPlanHollowRing => !IsAllPlanStepsDone && !HasPlanFailed;
    public string PlanSummaryText => $"{PlanDoneCount}/{PlanTotalCount} {(PlanTotalCount == 1 ? "step" : "steps")}";
    public bool HasReasoning => !string.IsNullOrWhiteSpace(Reasoning);
    public string ExpandChevronIcon => IsExpanded ? "chevron-down" : "chevron-right";
    public string ReasoningChevronIcon => IsReasoningExpanded ? "chevron-down" : "chevron-right";

    public string HeaderText
    {
        get
        {
            if (IsWorking)
            {
                return DurationSeconds >= 1
                    ? $"{LiveActionText} ({AgentActivityFormatter.FormatDuration(DurationSeconds)})"
                    : LiveActionText;
            }

            var durText = AgentActivityFormatter.FormatDuration(DurationSeconds);
            if (Steps.Count > 0)
            {
                return $"Worked for {durText} · {Steps.Count} {(Steps.Count == 1 ? "step" : "steps")}";
            }
            if (HasReasoning)
            {
                return $"Thought for {durText}";
            }
            return $"Worked for {durText}";
        }
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandChevronIcon));
    partial void OnIsReasoningExpandedChanged(bool value) => OnPropertyChanged(nameof(ReasoningChevronIcon));
    partial void OnIsWorkingChanged(bool value) => OnPropertyChanged(nameof(HeaderText));
    partial void OnDurationSecondsChanged(double value) => OnPropertyChanged(nameof(HeaderText));
    partial void OnLiveActionTextChanged(string value) => OnPropertyChanged(nameof(HeaderText));
    partial void OnReasoningChanged(string value)
    {
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(HeaderText));
    }

    public AssistantSegmentViewModel(AssistantSegment model)
    {
        Model = model;
        Text = model.Text;
        Reasoning = model.Reasoning;
        DurationSeconds = model.DurationSeconds;
        foreach (var s in model.Steps)
        {
            Steps.Add(new AgentStepViewModel(s));
        }
        foreach (var p in model.PlanSteps)
        {
            PlanSteps.Add(new PlanStepViewModel(p));
        }
    }

    public void UpdatePlanSteps(IReadOnlyList<PlanStepItem> steps)
    {
        var list = steps.Select(p => new PlanStepItem
        {
            Title = p.Title,
            Status = p.Status
        }).ToList();

        Model.PlanSteps = list;
        PlanSteps.Clear();
        foreach (var item in list)
        {
            PlanSteps.Add(new PlanStepViewModel(item));
        }

        OnPropertyChanged(nameof(PlanDoneCount));
        OnPropertyChanged(nameof(PlanTotalCount));
        OnPropertyChanged(nameof(IsAllPlanStepsDone));
        OnPropertyChanged(nameof(HasPlanInProgress));
        OnPropertyChanged(nameof(HasPlanFailed));
        OnPropertyChanged(nameof(ShowPlanHollowRing));
        OnPropertyChanged(nameof(PlanSummaryText));
    }

    public void NotifyStepsChanged()
    {
        OnPropertyChanged(nameof(HasSteps));
        OnPropertyChanged(nameof(HeaderText));
    }

    public void SyncToModel()
    {
        Model.Text = Text;
        Model.Reasoning = Reasoning;
        Model.DurationSeconds = DurationSeconds;
        Model.Steps = Steps.Select(s => s.Model).ToList();
        Model.PlanSteps = PlanSteps.Select(p => new PlanStepItem
        {
            Title = p.Model.Title,
            Status = p.Model.Status
        }).ToList();
    }
}

// Wrapper UI untuk lampiran konteks (file teks, folder, diff, atau gambar dengan thumbnail aman tanpa file lock)
public sealed partial class AttachmentViewModel : ObservableObject, IDisposable
{
    public ContextAttachment Model { get; }
    public string FullPath { get; }
    public bool IsImage => Model.Kind == AttachmentKind.Image;
    public bool IsNotImage => !IsImage;
    public string Label => Model.Label;

    public string MetadataText
    {
        get
        {
            if (IsImage)
            {
                var parts = new List<string>();
                if (Model.ImageWidth > 0 && Model.ImageHeight > 0)
                {
                    parts.Add($"{Model.ImageWidth}x{Model.ImageHeight}");
                }
                if (Model.FileSizeBytes > 0)
                {
                    parts.Add(ImageAttachmentHelper.FormatFileSize(Model.FileSizeBytes));
                }
                return parts.Count > 0 ? string.Join(" · ", parts) : "Image";
            }

            return Model.Kind.ToString();
        }
    }

    public string TooltipText => IsImage ? $"{Label} ({MetadataText}) — Click to preview" : Label;

    private Bitmap? _thumbnail;
    private bool _thumbnailAttempted;

    public Bitmap? Thumbnail
    {
        get
        {
            if (!IsImage) return null;
            if (!_thumbnailAttempted)
            {
                _thumbnailAttempted = true;
                _thumbnail = LoadThumbnail(FullPath, 320);
            }
            return _thumbnail;
        }
    }

    public AttachmentViewModel(ContextAttachment model, string? dataDirectory = null)
    {
        Model = model;
        FullPath = model.Kind == AttachmentKind.Image
            ? ImageAttachmentHelper.ResolveAttachmentPath(model.Path, dataDirectory)
            : model.Path;
    }

    private static Bitmap? LoadThumbnail(string path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(ms, decodeWidth);
        }
        catch
        {
            return null;
        }
    }

    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        var oldThumb = _thumbnail;
        _thumbnail = null;
        _thumbnailAttempted = true;
        OnPropertyChanged(nameof(Thumbnail));
        oldThumb?.Dispose();
    }
}

// Representasi satu baris file yang diubah dalam kartu ringkasan diff yang dapat dilipat
public sealed partial class FileDiffItemViewModel : ObservableObject
{
    public FileDiffRecord Record { get; }
    public string FileName { get; }
    public string DirectoryPath { get; }
    public bool HasDirectoryPath => !string.IsNullOrWhiteSpace(DirectoryPath);
    public string AddedText => $"+{Record.AddedLines}";
    public string RemovedText => $"-{Record.RemovedLines}";
    public string BadgeText { get; }
    public IBrush BadgeBrush { get; }
    public bool HasBadgeText => !string.IsNullOrEmpty(BadgeText);
    public string FallbackIconName { get; }

    public FileDiffItemViewModel(FileDiffRecord record)
    {
        Record = record;
        var norm = (record.RelativePath ?? string.Empty).Replace('\\', '/');
        FileName = Path.GetFileName(norm);
        var dir = Path.GetDirectoryName(norm)?.Replace('\\', '/') ?? string.Empty;
        DirectoryPath = string.IsNullOrWhiteSpace(dir) ? string.Empty : dir;

        (BadgeText, BadgeBrush, FallbackIconName) = FileBadgeHelper.Resolve(FileName);
    }
}

public sealed partial class ChatMessageViewModel : ObservableObject, IDisposable
{
    public ChatMessage Model { get; }

    public bool IsUser => Model.Role == "user";
    public bool IsAssistant => Model.Role == "assistant";

    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _reasoningContent = string.Empty;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private bool _isTimelineExpanded;
    [ObservableProperty] private bool _isReasoningExpanded;
    [ObservableProperty] private bool _isDiffListExpanded;
    [ObservableProperty] private string _modelDisplay = string.Empty;
    [ObservableProperty] private string _providerName = string.Empty;
    [ObservableProperty] private MessageFeedback _feedback;
    [ObservableProperty] private string _usageText = string.Empty;

    public IBrush FeedbackUpBrush => Feedback == MessageFeedback.Up
        ? SolidColorBrush.Parse("#34d399")
        : SolidColorBrush.Parse("#71717a");

    public IBrush FeedbackDownBrush => Feedback == MessageFeedback.Down
        ? SolidColorBrush.Parse("#f87171")
        : SolidColorBrush.Parse("#71717a");

    partial void OnFeedbackChanged(MessageFeedback value)
    {
        OnPropertyChanged(nameof(FeedbackUpBrush));
        OnPropertyChanged(nameof(FeedbackDownBrush));
    }

    public string TimelineChevronIcon => IsTimelineExpanded ? "chevron-down" : "chevron-right";
    public string ReasoningChevronIcon => IsReasoningExpanded ? "chevron-down" : "chevron-right";
    public string DiffListChevronIcon => IsDiffListExpanded ? "chevron-down" : "chevron-right";

    partial void OnIsTimelineExpandedChanged(bool value) => OnPropertyChanged(nameof(TimelineChevronIcon));
    partial void OnIsReasoningExpandedChanged(bool value) => OnPropertyChanged(nameof(ReasoningChevronIcon));
    partial void OnIsDiffListExpandedChanged(bool value) => OnPropertyChanged(nameof(DiffListChevronIcon));

    public System.Collections.ObjectModel.ObservableCollection<AssistantSegmentViewModel> Segments { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<PlanStepViewModel> PlanSteps { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<AgentStepViewModel> Steps { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<FileDiffRecord> FileDiffs { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<FileDiffItemViewModel> DiffItems { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<AttachmentViewModel> Attachments { get; } = [];

    public bool HasPlanSteps => PlanSteps.Count > 0;
    public bool ShowLivePlanFooter => IsStreaming && HasPlanSteps;
    public string LivePlanFooterText
    {
        get
        {
            var action = Segments.LastOrDefault(s => s.IsActivity && s.IsWorking)?.LiveActionText;
            var baseText = string.IsNullOrWhiteSpace(action) ? LiveStatusSummary : action;
            return DurationSeconds >= 1
                ? $"{baseText}  {AgentActivityFormatter.FormatDuration(DurationSeconds)}"
                : baseText;
        }
    }

    public bool HasSteps => Steps.Count > 0;
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);
    public bool HasReasoning => !string.IsNullOrWhiteSpace(ReasoningContent);
    public bool HasDiffs => FileDiffs.Count > 0;
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasUsage => !string.IsNullOrWhiteSpace(UsageText);
    public bool ShowWorkedHeader => IsAssistant && (IsStreaming || DurationSeconds > 0 || HasSteps);
    public bool ShowThinkingPlaceholder => IsAssistant && IsStreaming && Segments.Count == 0 && !HasPlanSteps;
    public string LiveStatusSummary
    {
        get
        {
            var active = Segments.LastOrDefault(s => s.IsActivity && s.IsWorking);
            return active is not null ? active.LiveActionText : "Thinking...";
        }
    }
    public string StreamingStatusText =>
        DurationSeconds >= 1 ? $"{LiveStatusSummary} ({AgentActivityFormatter.FormatDuration(DurationSeconds)})" : LiveStatusSummary;

    public string WorkedHeaderText => IsStreaming
        ? (DurationSeconds >= 1 ? $"Working... ({AgentActivityFormatter.FormatDuration(DurationSeconds)})" : "Working...")
        : $"Worked for {AgentActivityFormatter.FormatDuration(DurationSeconds)}";

    partial void OnContentChanged(string value)
    {
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    partial void OnReasoningContentChanged(string value)
    {
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    partial void OnIsStreamingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowWorkedHeader));
        OnPropertyChanged(nameof(WorkedHeaderText));
        OnPropertyChanged(nameof(ShowLivePlanFooter));
        OnPropertyChanged(nameof(LivePlanFooterText));
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    partial void OnDurationSecondsChanged(double value)
    {
        OnPropertyChanged(nameof(ShowWorkedHeader));
        OnPropertyChanged(nameof(WorkedHeaderText));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    public string DiffSummaryText
    {
        get
        {
            var files = FileDiffs.Select(d => d.RelativePath).Distinct().Count();
            var added = FileDiffs.Sum(d => d.AddedLines);
            var removed = FileDiffs.Sum(d => d.RemovedLines);
            return $"{files} file{(files == 1 ? "" : "s")} changed +{added} -{removed}";
        }
    }

    public int DiffAddedTotal => FileDiffs.Sum(d => d.AddedLines);
    public int DiffRemovedTotal => FileDiffs.Sum(d => d.RemovedLines);
    public string DiffFilesCountText => $"{FileDiffs.Count} file{(FileDiffs.Count == 1 ? "" : "s")} changed";
    public string DiffAddedTotalText => $"+{DiffAddedTotal}";
    public string DiffRemovedTotalText => $"-{DiffRemovedTotal}";

    public void UpsertFileDiff(FileDiffRecord diff)
    {
        var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
        diff.RelativePath = normalized;

        var existingIdx = -1;
        for (var i = 0; i < FileDiffs.Count; i++)
        {
            if (FileDiffs[i].RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }

        var vm = new FileDiffItemViewModel(diff);
        if (existingIdx >= 0)
        {
            FileDiffs[existingIdx] = diff;
            DiffItems[existingIdx] = vm;
        }
        else
        {
            FileDiffs.Add(diff);
            DiffItems.Add(vm);
        }

        RefreshComputed();
    }

    public string RelativeTimeText
    {
        get
        {
            var diff = DateTimeOffset.Now - Model.Timestamp;
            if (diff.TotalMinutes < 1) return "just now";
            if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}m ago";
            if (diff.TotalDays < 1) return $"{(int)diff.TotalHours}h ago";
            return Model.Timestamp.ToString("MMM d");
        }
    }

    public ChatMessageViewModel(ChatMessage model, string? dataDirectory = null)
    {
        Model = model;
        Content = model.Content;
        ReasoningContent = model.ReasoningContent;
        DurationSeconds = model.DurationSeconds;
        ModelDisplay = model.ModelDisplay;
        ProviderName = model.ProviderName;
        Feedback = model.Feedback;
        if (model.Usage is not null && model.Usage.TotalTokens > 0)
        {
            UsageText = $"{model.Usage.TotalTokens:N0} tok" +
                        (model.Usage.EstimatedCostUsd > 0 ? $" · {Services.AppCurrencyManager.Format(model.Usage.EstimatedCostUsd)}" : string.Empty);
        }

        foreach (var s in model.Steps)
        {
            Steps.Add(new AgentStepViewModel(s));
        }
        foreach (var p in model.PlanSteps)
        {
            PlanSteps.Add(new PlanStepViewModel(p));
        }
        foreach (var d in model.FileDiffs)
        {
            UpsertFileDiff(d);
        }
        foreach (var a in model.Attachments)
        {
            Attachments.Add(new AttachmentViewModel(a, dataDirectory));
        }

        if (IsAssistant)
        {
            if (model.Segments.Count > 0)
            {
                foreach (var seg in model.Segments)
                {
                    Segments.Add(new AssistantSegmentViewModel(seg) { IsExpanded = false, IsWorking = false });
                }
            }
            else
            {
                // Kompatibilitas mundur untuk riwayat chat lama yang belum punya Segments
                if (model.Steps.Count > 0 || !string.IsNullOrWhiteSpace(model.ReasoningContent))
                {
                    Segments.Add(new AssistantSegmentViewModel(new AssistantSegment
                    {
                        Kind = AssistantSegmentKind.Activity,
                        Reasoning = model.ReasoningContent,
                        Steps = [.. model.Steps],
                        DurationSeconds = model.DurationSeconds
                    })
                    {
                        IsExpanded = false,
                        IsWorking = false
                    });
                }

                if (!string.IsNullOrWhiteSpace(model.Content))
                {
                    Segments.Add(new AssistantSegmentViewModel(new AssistantSegment
                    {
                        Kind = AssistantSegmentKind.Text,
                        Text = model.Content
                    }));
                }
            }

            // Kompatibilitas mundur: pastikan kartu checklist plan tetap tampil meski riwayat lama belum menyimpan segmen Plan
            if (model.PlanSteps.Count > 0 && !Segments.Any(s => s.IsPlan))
            {
                var planSeg = new AssistantSegmentViewModel(new AssistantSegment
                {
                    Kind = AssistantSegmentKind.Plan,
                    PlanSteps = [.. model.PlanSteps]
                });
                var insertIdx = Segments.Count > 0 && Segments[0].IsActivity ? 1 : 0;
                Segments.Insert(insertIdx, planSeg);
            }
        }
    }

    public void AppendStreamingText(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;

        if (Segments.Count == 0 || !Segments[^1].IsText)
        {
            FinalizeActiveActivitySegment();
            // Lipat otomatis kartu plan jika seluruh langkah sudah selesai sebelum jawaban akhir dimulai
            if (Segments.FirstOrDefault(s => s.IsPlan) is { IsAllPlanStepsDone: true } donePlanSeg)
            {
                donePlanSeg.IsExpanded = false;
            }
            Segments.Add(new AssistantSegmentViewModel(new AssistantSegment
            {
                Kind = AssistantSegmentKind.Text
            })
            {
                IsStreaming = true
            });
        }

        var textSeg = Segments[^1];
        textSeg.IsStreaming = true;
        textSeg.Text += delta;
        textSeg.Model.Text = textSeg.Text;
        Content = string.Join("\n\n", Segments.Where(s => s.IsText && !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text.Trim()));
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    public void AppendStreamingReasoning(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;

        // Abaikan chunk thought kosong/spasi jika belum ada segmen aktivitas aktif
        if (string.IsNullOrWhiteSpace(delta) && Segments.LastOrDefault() is not { IsActivity: true, IsWorking: true })
        {
            return;
        }

        // Jangan memecah kalimat teks yang sedang mengalir (mis. "Tes" -> "baseline") dengan blok "Thought for 0.1s >"
        if (Segments.LastOrDefault() is { IsText: true } lastText && IsMidSentenceText(lastText.Text))
        {
            var prevActivity = Segments.LastOrDefault(s => s.IsActivity);
            if (prevActivity is not null)
            {
                prevActivity.Reasoning += delta;
                prevActivity.Model.Reasoning = prevActivity.Reasoning;
            }
            else
            {
                var preSeg = new AssistantSegmentViewModel(new AssistantSegment
                {
                    Kind = AssistantSegmentKind.Activity,
                    Reasoning = delta,
                    DurationSeconds = 0.1
                })
                {
                    IsExpanded = false,
                    IsWorking = false,
                    LiveActionText = "Thinking..."
                };
                Segments.Insert(Segments.Count - 1, preSeg);
            }

            ReasoningContent += delta;
            OnPropertyChanged(nameof(ShowThinkingPlaceholder));
            OnPropertyChanged(nameof(StreamingStatusText));
            return;
        }

        var seg = EnsureActiveActivitySegment("Thinking...");
        seg.Reasoning += delta;
        seg.Model.Reasoning = seg.Reasoning;
        if (seg.Steps.Count == 0)
        {
            seg.LiveActionText = "Thinking...";
        }

        ReasoningContent += delta;
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
        OnPropertyChanged(nameof(StreamingStatusText));
    }

    private static bool IsMidSentenceText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.EndsWith('\n') || text.EndsWith('\r')) return false;
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0) return false;
        var last = trimmed[^1];
        return last is not ('.' or '!' or '?' or ':' or ';' or ')' or ']' or '}' or '"' or '\'' or '`' or '…');
    }

    public void UpsertStreamingStep(AgentStepItem step)
    {
        for (var i = Segments.Count - 1; i >= 0; i--)
        {
            var existingSeg = Segments[i];
            if (!existingSeg.IsActivity) continue;
            var match = existingSeg.Steps.FirstOrDefault(s => s.Model.Id == step.Id);
            if (match is not null)
            {
                match.Sync();
                // Sinkronkan pula koleksi Steps global bila menggunakan instance terpisah (mis. hasil load riwayat)
                var globalMatch = Steps.FirstOrDefault(s => s.Model.Id == step.Id);
                if (globalMatch is null)
                {
                    Steps.Add(match);
                }
                else if (!ReferenceEquals(globalMatch, match))
                {
                    globalMatch.Sync();
                }

                if (step.Status == AgentStepStatus.Running || match == existingSeg.Steps.LastOrDefault())
                {
                    existingSeg.LiveActionText = AgentActivityFormatter.FormatLiveAction(step, existingSeg.HasReasoning);
                }
                existingSeg.NotifyStepsChanged();
                OnPropertyChanged(nameof(LiveStatusSummary));
                OnPropertyChanged(nameof(StreamingStatusText));
                OnPropertyChanged(nameof(LivePlanFooterText));
                OnPropertyChanged(nameof(HasSteps));
                return;
            }
        }

        var stepVm = new AgentStepViewModel(step);
        var seg = EnsureActiveActivitySegment(AgentActivityFormatter.FormatLiveAction(step, false));
        seg.Steps.Add(stepVm);
        seg.LiveActionText = AgentActivityFormatter.FormatLiveAction(step, seg.HasReasoning);
        seg.NotifyStepsChanged();

        // Bagikan instance AgentStepViewModel yang sama di seg.Steps dan Steps agar status selalu sinkron
        var existingGlobal = Steps.FirstOrDefault(s => s.Model.Id == step.Id);
        if (existingGlobal is null)
        {
            Steps.Add(stepVm);
        }
        else if (!ReferenceEquals(existingGlobal, stepVm))
        {
            existingGlobal.Sync();
        }

        RefreshComputed();
    }

    public void UpdatePlanSteps(IReadOnlyList<PlanStepItem> steps)
    {
        var list = steps.Select(p => new PlanStepItem
        {
            Title = p.Title,
            Status = p.Status
        }).ToList();

        Model.PlanSteps = list;
        PlanSteps.Clear();
        foreach (var item in list)
        {
            PlanSteps.Add(new PlanStepViewModel(item));
        }

        // Hapus kartu plan bila pembaruan eksplisit mengosongkan daftar langkah agar tidak menampilkan kartu kosong 0/0
        if (list.Count == 0)
        {
            for (var i = Segments.Count - 1; i >= 0; i--)
            {
                if (Segments[i].IsPlan)
                {
                    Segments.RemoveAt(i);
                }
            }
            OnPropertyChanged(nameof(HasPlanSteps));
            OnPropertyChanged(nameof(ShowLivePlanFooter));
            OnPropertyChanged(nameof(LivePlanFooterText));
            OnPropertyChanged(nameof(ShowThinkingPlaceholder));
            return;
        }

        // Tempatkan kartu plan secara kronologis dan otomatis geser mengikuti aktivitas terbaru (Opsi B)
        var planSeg = Segments.FirstOrDefault(s => s.IsPlan);
        if (planSeg is null)
        {
            FinalizeActiveActivitySegment();
            planSeg = new AssistantSegmentViewModel(new AssistantSegment
            {
                Kind = AssistantSegmentKind.Plan
            })
            {
                IsExpanded = IsStreaming
            };
            Segments.Add(planSeg);
        }
        planSeg.UpdatePlanSteps(list);

        if (IsStreaming)
        {
            MovePlanSegmentToActivePosition();
            planSeg.IsExpanded = !planSeg.IsAllPlanStepsDone;
        }
        else
        {
            planSeg.IsExpanded = false;
        }

        OnPropertyChanged(nameof(HasPlanSteps));
        OnPropertyChanged(nameof(ShowLivePlanFooter));
        OnPropertyChanged(nameof(LivePlanFooterText));
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
    }

    private void MovePlanSegmentToActivePosition()
    {
        var planIdx = -1;
        for (var i = 0; i < Segments.Count; i++)
        {
            if (Segments[i].IsPlan)
            {
                planIdx = i;
                break;
            }
        }
        if (planIdx < 0)
        {
            return;
        }

        // Posisikan tepat di atas aktivitas aktif (bila ada), atau di paling bawah setelah komentar sebelumnya
        var lastIsWorkingActivity = Segments.Count > 0 && Segments[^1].IsActivity && Segments[^1].IsWorking;
        var targetIdx = lastIsWorkingActivity ? Segments.Count - 2 : Segments.Count - 1;
        if (targetIdx >= 0 && targetIdx < Segments.Count && planIdx != targetIdx)
        {
            Segments.Move(planIdx, targetIdx);
        }
    }

    public void TickStreamingDuration(double totalElapsedSeconds)
    {
        DurationSeconds = Math.Floor(totalElapsedSeconds);
        if (Segments.LastOrDefault() is { IsActivity: true, IsWorking: true } activeSeg && activeSeg.ActivityStopwatch is { } sw)
        {
            activeSeg.DurationSeconds = Math.Floor(sw.Elapsed.TotalSeconds);
        }
        OnPropertyChanged(nameof(LivePlanFooterText));
    }

    public void FinishStreaming(ChatMessage targetModel, AgentStepStatus? incompleteStepStatus = null)
    {
        // Tandai seluruh langkah yang masih Running sebagai Denied/Failed saat turn dibatalkan atau error
        if (incompleteStepStatus is { } terminalStatus)
        {
            var updatedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var seg in Segments)
            {
                foreach (var stepVm in seg.Steps)
                {
                    if (stepVm.Model.Status == AgentStepStatus.Running || stepVm.Status == AgentStepStatus.Running)
                    {
                        stepVm.Model.Status = terminalStatus;
                        stepVm.Sync();
                        updatedIds.Add(stepVm.Model.Id);
                    }
                }
                seg.NotifyStepsChanged();
            }

            foreach (var stepVm in Steps)
            {
                if (stepVm.Model.Status == AgentStepStatus.Running ||
                    stepVm.Status == AgentStepStatus.Running ||
                    updatedIds.Contains(stepVm.Model.Id))
                {
                    if (stepVm.Model.Status == AgentStepStatus.Running)
                    {
                        stepVm.Model.Status = terminalStatus;
                    }
                    stepVm.Sync();
                }
            }
        }

        foreach (var seg in Segments)
        {
            seg.IsStreaming = false;
            if (seg.IsWorking)
            {
                if (seg.ActivityStopwatch is { } sw)
                {
                    sw.Stop();
                    seg.DurationSeconds = Math.Round(Math.Max(0.1, sw.Elapsed.TotalSeconds), 1);
                }
                seg.IsWorking = false;
            }
            seg.SyncToModel();
        }

        if (Segments.Count == 0 && !string.IsNullOrWhiteSpace(targetModel.Content))
        {
            Segments.Add(new AssistantSegmentViewModel(new AssistantSegment
            {
                Kind = AssistantSegmentKind.Text,
                Text = targetModel.Content
            }));
        }

        targetModel.Segments = Segments.Select(s => s.Model).ToList();
        var joinedText = string.Join("\n\n", Segments.Where(s => s.IsText && !string.IsNullOrWhiteSpace(s.Text)).Select(s => s.Text.Trim()));
        if (!string.IsNullOrWhiteSpace(joinedText))
        {
            targetModel.Content = joinedText;
            Content = joinedText;
        }
        else
        {
            Content = targetModel.Content;
        }

        // Sinkronkan Steps ke model persisten agar riwayat langkah tetap tersimpan meski turn dibatalkan/error
        if (targetModel.Steps.Count == 0)
        {
            var syncedSteps = Steps.Count > 0
                ? Steps.Select(s => s.Model).ToList()
                : Segments.Where(s => s.IsActivity).SelectMany(s => s.Steps.Select(st => st.Model)).ToList();
            if (syncedSteps.Count > 0)
            {
                targetModel.Steps = syncedSteps;
            }
        }
        else if (incompleteStepStatus is { } terminalStepStatus)
        {
            foreach (var st in targetModel.Steps)
            {
                if (st.Status == AgentStepStatus.Running)
                {
                    st.Status = terminalStepStatus;
                }
            }
        }

        // Sinkronkan FileDiffs dua arah agar diff parsial saat cancel/error tetap tersimpan untuk reload dan /rewind
        if (FileDiffs.Count > 0)
        {
            var mergedDiffs = new List<FileDiffRecord>(targetModel.FileDiffs);
            foreach (var diff in FileDiffs)
            {
                var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
                var exists = mergedDiffs.Any(d =>
                    (d.RelativePath ?? string.Empty).Replace('\\', '/')
                        .Equals(normalized, StringComparison.OrdinalIgnoreCase));
                if (!exists)
                {
                    mergedDiffs.Add(diff);
                }
            }
            targetModel.FileDiffs = mergedDiffs;
        }

        if (targetModel.FileDiffs.Count > 0)
        {
            foreach (var diff in targetModel.FileDiffs)
            {
                var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
                if (!FileDiffs.Any(d => (d.RelativePath ?? string.Empty).Replace('\\', '/')
                        .Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    UpsertFileDiff(diff);
                }
            }
        }

        // Sinkronkan ReasoningContent dan DurationSeconds ke model persisten
        if (!string.IsNullOrWhiteSpace(ReasoningContent) && string.IsNullOrWhiteSpace(targetModel.ReasoningContent))
        {
            targetModel.ReasoningContent = ReasoningContent.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(targetModel.ReasoningContent) && string.IsNullOrWhiteSpace(ReasoningContent))
        {
            ReasoningContent = targetModel.ReasoningContent;
        }

        if (DurationSeconds > 0 && targetModel.DurationSeconds <= 0)
        {
            targetModel.DurationSeconds = Math.Round(DurationSeconds, 1);
        }
        else if (targetModel.DurationSeconds > 0)
        {
            DurationSeconds = targetModel.DurationSeconds;
        }

        // Sinkronkan PlanSteps ke model persisten dalam satu jalur tunggal dan ubah langkah InProgress saat turn gagal/dibatalkan
        if (PlanSteps.Count == 0 && targetModel.PlanSteps.Count > 0)
        {
            foreach (var item in targetModel.PlanSteps)
            {
                PlanSteps.Add(new PlanStepViewModel(new PlanStepItem
                {
                    Title = item.Title,
                    Status = item.Status
                }));
            }
        }

        if (PlanSteps.Count > 0)
        {
            if (incompleteStepStatus is { } terminalPlanStepStatus)
            {
                var nextPlanStatus = terminalPlanStepStatus == AgentStepStatus.Denied
                    ? PlanStepStatus.Skipped
                    : PlanStepStatus.Failed;
                foreach (var p in PlanSteps)
                {
                    if (p.Status == PlanStepStatus.InProgress)
                    {
                        p.Model.Status = nextPlanStatus;
                        p.Sync();
                    }
                }
            }
            targetModel.PlanSteps = PlanSteps.Select(p => new PlanStepItem
            {
                Title = p.Model.Title,
                Status = p.Model.Status
            }).ToList();

            var planSeg = Segments.FirstOrDefault(s => s.IsPlan);
            if (planSeg is null)
            {
                planSeg = new AssistantSegmentViewModel(new AssistantSegment
                {
                    Kind = AssistantSegmentKind.Plan
                });
                var insertIdx = Segments.Count > 0 && Segments[0].IsActivity ? 1 : 0;
                Segments.Insert(insertIdx, planSeg);
            }
            planSeg.UpdatePlanSteps(targetModel.PlanSteps);
            planSeg.IsExpanded = false;
            targetModel.Segments = Segments.Select(s => s.Model).ToList();
        }

        IsStreaming = false;
        RefreshComputed();
    }

    private AssistantSegmentViewModel EnsureActiveActivitySegment(string initialAction)
    {
        // Tandai segmen teks sebelumnya selesai streaming agar syntax highlighting async segera berjalan
        foreach (var s in Segments)
        {
            if (s.IsText && s.IsStreaming)
            {
                s.IsStreaming = false;
            }
        }

        if (Segments.LastOrDefault() is { IsActivity: true } lastAct)
        {
            if (!lastAct.IsWorking)
            {
                lastAct.IsWorking = true;
                lastAct.ActivityStopwatch = Stopwatch.StartNew();
            }
            return lastAct;
        }

        var seg = new AssistantSegmentViewModel(new AssistantSegment
        {
            Kind = AssistantSegmentKind.Activity
        })
        {
            IsExpanded = false,
            IsWorking = true,
            LiveActionText = initialAction,
            ActivityStopwatch = Stopwatch.StartNew()
        };
        Segments.Add(seg);
        if (IsStreaming)
        {
            MovePlanSegmentToActivePosition();
        }
        return seg;
    }

    private void FinalizeActiveActivitySegment()
    {
        if (Segments.LastOrDefault() is { IsActivity: true, IsWorking: true } activeSeg)
        {
            if (activeSeg.ActivityStopwatch is { } sw)
            {
                sw.Stop();
                activeSeg.DurationSeconds = Math.Round(Math.Max(0.1, sw.Elapsed.TotalSeconds), 1);
            }
            activeSeg.IsWorking = false;
            activeSeg.SyncToModel();

            // Hapus segmen Thought kosong tanpa langkah agar tidak menimbulkan baris "Thought for 0.1s >" kosong
            if (activeSeg.Steps.Count == 0 && string.IsNullOrWhiteSpace(activeSeg.Reasoning))
            {
                Segments.Remove(activeSeg);
            }
        }
    }

    public void RefreshComputed()
    {
        OnPropertyChanged(nameof(HasPlanSteps));
        OnPropertyChanged(nameof(ShowLivePlanFooter));
        OnPropertyChanged(nameof(LivePlanFooterText));
        OnPropertyChanged(nameof(HasSteps));
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(HasDiffs));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(ShowWorkedHeader));
        OnPropertyChanged(nameof(WorkedHeaderText));
        OnPropertyChanged(nameof(ShowThinkingPlaceholder));
        OnPropertyChanged(nameof(StreamingStatusText));
        OnPropertyChanged(nameof(DiffSummaryText));
        OnPropertyChanged(nameof(DiffAddedTotal));
        OnPropertyChanged(nameof(DiffRemovedTotal));
        OnPropertyChanged(nameof(DiffFilesCountText));
        OnPropertyChanged(nameof(DiffAddedTotalText));
        OnPropertyChanged(nameof(DiffRemovedTotalText));
    }

    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        KryonDesk.Core.Agent.ChatMessageWindowHelper.ClearAndDispose(Attachments);
    }
}

public sealed partial class PlanStepViewModel : ObservableObject
{
    private static readonly IBrush DoneBrush = new ImmutableSolidColorBrush(Color.Parse("#9a9aa6"));
    private static readonly IBrush InProgressBrush = new ImmutableSolidColorBrush(Color.Parse("#f3f4f6"));
    private static readonly IBrush PendingBrush = new ImmutableSolidColorBrush(Color.Parse("#e5e7eb"));
    private static readonly IBrush FailedBrush = new ImmutableSolidColorBrush(Color.Parse("#f87171"));

    public PlanStepItem Model { get; }

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private PlanStepStatus _status;

    public bool IsDone => Status == PlanStepStatus.Done;
    public bool IsInProgress => Status == PlanStepStatus.InProgress;
    public bool IsPending => Status == PlanStepStatus.Pending;
    public bool IsFailed => Status == PlanStepStatus.Failed;
    public bool IsSkipped => Status == PlanStepStatus.Skipped;

    public FontWeight TitleWeight => Status == PlanStepStatus.InProgress ? FontWeight.SemiBold : FontWeight.Normal;
    public IBrush TitleForegroundBrush => Status switch
    {
        PlanStepStatus.Done or PlanStepStatus.Skipped => DoneBrush,
        PlanStepStatus.InProgress => InProgressBrush,
        PlanStepStatus.Failed => FailedBrush,
        _ => PendingBrush
    };

    public PlanStepViewModel(PlanStepItem model)
    {
        Model = model;
        Sync();
    }

    public void Sync()
    {
        Title = Model.Title;
        Status = Model.Status;
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsSkipped));
        OnPropertyChanged(nameof(TitleWeight));
        OnPropertyChanged(nameof(TitleForegroundBrush));
    }
}

public sealed partial class OpenedFileTabViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush ActiveBg = new ImmutableSolidColorBrush(Color.Parse("#181822"));
    private static readonly IBrush InactiveBg = Brushes.Transparent;
    private static readonly IBrush ActiveBorder = new ImmutableSolidColorBrush(Color.Parse("#2f2f3d"));
    private static readonly IBrush InactiveBorder = Brushes.Transparent;
    private static readonly IBrush ActiveFg = new ImmutableSolidColorBrush(Color.Parse("#f3f4f6"));
    private static readonly IBrush InactiveFg = new ImmutableSolidColorBrush(Color.Parse("#9a9aa6"));
    private static readonly IBrush ActiveEditFg = new ImmutableSolidColorBrush(Color.Parse("#60a5fa"));
    private bool _disposed;

    public string FullPath { get; }
    public string FileName { get; }
    public string BreadcrumbText { get; }
    public string BadgeGlyph { get; }
    public IBrush BadgeColorBrush { get; }
    public bool IsRemote { get; init; }
    public string? SshHostId { get; init; }
    public string? RemotePath { get; init; }
    public string? RemoteHostLabel { get; init; }
    public string TabKey => IsRemote ? $"ssh://{SshHostId}:{RemotePath}" : FullPath;
    public string TooltipText => IsRemote ? $"SSH ({RemoteHostLabel}): {RemotePath}" : FullPath;

    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _savedContent = string.Empty;
    [ObservableProperty] private string _statusNote = string.Empty;
    [ObservableProperty] private bool _isBinary;
    [ObservableProperty] private bool _isImage;
    [ObservableProperty] private Bitmap? _imagePreviewBitmap;
    [ObservableProperty] private int _imageWidth;
    [ObservableProperty] private int _imageHeight;
    [ObservableProperty] private string _imageFormatLabel = string.Empty;
    [ObservableProperty] private double _imageZoom = 1.0;
    [ObservableProperty] private bool _isImageFitToPanel = true;
    [ObservableProperty] private bool _isTruncated;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private int? _highlightStartLine;
    [ObservableProperty] private int? _highlightEndLine;
    [ObservableProperty] private int _scrollTriggerVersion;
    [ObservableProperty] private bool _isActive;

    public bool ShowImagePreview => IsImage && ImagePreviewBitmap is not null;
    public bool ShowBinaryFallback => IsBinary && !ShowImagePreview;
    public bool ShowImageFitMode => ShowImagePreview && IsImageFitToPanel;
    public bool ShowImageZoomMode => ShowImagePreview && !IsImageFitToPanel;
    public double ScaledImageWidth => ImageWidth > 0 ? Math.Max(1.0, Math.Round(ImageWidth * ImageZoom)) : double.NaN;
    public double ScaledImageHeight => ImageHeight > 0 ? Math.Max(1.0, Math.Round(ImageHeight * ImageZoom)) : double.NaN;
    public string ImageZoomLabel => IsImageFitToPanel ? "Fit" : $"{Math.Round(ImageZoom * 100):0}%";
    public string ImageDimensionsText => ImageWidth > 0 && ImageHeight > 0 ? $"{ImageWidth} × {ImageHeight} px" : string.Empty;

    public bool CanEdit => !IsBinary && !IsImage && !IsTruncated && !IsRemote;
    public bool IsReadOnly => !IsEditMode || !CanEdit;
    public string EditDisabledReason => IsRemote
        ? "Remote SSH files are currently read-only."
        : (IsImage
            ? "Image preview cannot be edited as text."
            : (IsBinary
                ? "Binary files cannot be edited."
                : (IsTruncated ? "Files larger than 1.5 MB are truncated and read-only." : string.Empty)));
    public string EditModeTooltip => IsEditMode
        ? "Switch to Read-Only"
        : (CanEdit ? "Edit file inline" : EditDisabledReason);
    public string EditModeLabel => IsEditMode ? "Editing" : "Read-Only";
    public IBrush EditToggleForeground => IsEditMode ? ActiveEditFg : InactiveFg;
    public string EditorFooterHint => IsImage
        ? "Image preview · Use Fit / Zoom controls"
        : (IsEditMode
            ? "Editing · Ctrl+S save · Ctrl+L quote"
            : (CanEdit ? "Read-Only · Click Edit to modify · Ctrl+L quote" : EditDisabledReason));

    public bool HasLineRangeBadge => HighlightStartLine is >= 1;
    public string LineRangeBadge => HighlightStartLine is { } start && start >= 1
        ? (HighlightEndLine is { } end && end > start ? $"L{start}–L{end}" : $"L{start}")
        : string.Empty;

    public IBrush TabBackgroundBrush => IsActive ? ActiveBg : InactiveBg;
    public IBrush TabBorderBrush => IsActive ? ActiveBorder : InactiveBorder;
    public IBrush TabForegroundBrush => IsActive ? ActiveFg : InactiveFg;

    partial void OnContentChanged(string value)
    {
        var dirty = CanEdit && !string.Equals(value ?? string.Empty, SavedContent ?? string.Empty, StringComparison.Ordinal);
        if (IsDirty != dirty)
        {
            IsDirty = dirty;
        }
    }

    partial void OnIsBinaryChanged(bool value)
    {
        NotifyEditStateChanged();
        NotifyImagePreviewChanged();
    }

    partial void OnIsImageChanged(bool value)
    {
        NotifyEditStateChanged();
        NotifyImagePreviewChanged();
    }

    partial void OnImagePreviewBitmapChanged(Bitmap? value) => NotifyImagePreviewChanged();
    partial void OnImageWidthChanged(int value) => NotifyImagePreviewChanged();
    partial void OnImageHeightChanged(int value) => NotifyImagePreviewChanged();
    partial void OnImageZoomChanged(double value) => NotifyImagePreviewChanged();
    partial void OnIsImageFitToPanelChanged(bool value) => NotifyImagePreviewChanged();
    partial void OnIsTruncatedChanged(bool value) => NotifyEditStateChanged();
    partial void OnIsEditModeChanged(bool value) => NotifyEditStateChanged();
    partial void OnIsDirtyChanged(bool value) => NotifyEditStateChanged();

    private void NotifyImagePreviewChanged()
    {
        OnPropertyChanged(nameof(ShowImagePreview));
        OnPropertyChanged(nameof(ShowBinaryFallback));
        OnPropertyChanged(nameof(ShowImageFitMode));
        OnPropertyChanged(nameof(ShowImageZoomMode));
        OnPropertyChanged(nameof(ScaledImageWidth));
        OnPropertyChanged(nameof(ScaledImageHeight));
        OnPropertyChanged(nameof(ImageZoomLabel));
        OnPropertyChanged(nameof(ImageDimensionsText));
    }

    public void SetImagePreview(Bitmap? nextBitmap, int width, int height, string formatLabel, string statusNote)
    {
        if (_disposed)
        {
            nextBitmap?.Dispose();
            return;
        }

        // Tukar referensi sebelum membuang bitmap lama agar kontrol <Image> tidak membaca bitmap ter-dispose
        var oldBitmap = ImagePreviewBitmap;
        ImagePreviewBitmap = nextBitmap;
        oldBitmap?.Dispose();

        ImageWidth = Math.Max(0, width);
        ImageHeight = Math.Max(0, height);
        ImageFormatLabel = formatLabel ?? string.Empty;
        IsImage = nextBitmap is not null;
        IsBinary = true;
        IsTruncated = false;
        IsEditMode = false;
        IsDirty = false;
        SavedContent = string.Empty;
        Content = string.Empty;
        StatusNote = statusNote;
        NotifyImagePreviewChanged();
        NotifyEditStateChanged();
    }

    public void ClearImagePreview()
    {
        var oldBitmap = ImagePreviewBitmap;
        ImagePreviewBitmap = null;
        oldBitmap?.Dispose();
        ImageWidth = 0;
        ImageHeight = 0;
        ImageFormatLabel = string.Empty;
        IsImage = false;
        IsImageFitToPanel = true;
        ImageZoom = 1.0;
        NotifyImagePreviewChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearImagePreview();
    }

    private void NotifyEditStateChanged()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(EditDisabledReason));
        OnPropertyChanged(nameof(EditModeTooltip));
        OnPropertyChanged(nameof(EditModeLabel));
        OnPropertyChanged(nameof(EditToggleForeground));
        OnPropertyChanged(nameof(EditorFooterHint));
    }

    public void MarkSaved(string content, string statusNote)
    {
        SavedContent = content;
        Content = content;
        StatusNote = statusNote;
        IsDirty = false;
    }

    partial void OnHighlightStartLineChanged(int? value)
    {
        OnPropertyChanged(nameof(HasLineRangeBadge));
        OnPropertyChanged(nameof(LineRangeBadge));
    }

    partial void OnHighlightEndLineChanged(int? value)
    {
        OnPropertyChanged(nameof(HasLineRangeBadge));
        OnPropertyChanged(nameof(LineRangeBadge));
    }

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(TabBackgroundBrush));
        OnPropertyChanged(nameof(TabBorderBrush));
        OnPropertyChanged(nameof(TabForegroundBrush));
    }

    public OpenedFileTabViewModel(
        string fullPath,
        string breadcrumbText,
        string badgeGlyph,
        string badgeColorHex)
    {
        FullPath = fullPath;
        var sepIdx = fullPath.LastIndexOfAny(['/', '\\']);
        FileName = sepIdx >= 0 && sepIdx + 1 < fullPath.Length ? fullPath[(sepIdx + 1)..] : Path.GetFileName(fullPath);
        BreadcrumbText = breadcrumbText;
        BadgeGlyph = badgeGlyph;
        BadgeColorBrush = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush(badgeColorHex, Brushes.LightGray);
    }
}

public sealed class FileBrowserEntryViewModel
{
    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsRemote { get; }
    public string SizeText { get; }
    public string BadgeGlyph { get; }
    public IBrush BadgeColorBrush { get; }
    public bool HasFileBadge => !IsDirectory;

    public FileBrowserEntryViewModel(
        string name,
        string fullPath,
        bool isDirectory,
        bool isRemote,
        long sizeBytes)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsRemote = isRemote;
        SizeText = isDirectory ? string.Empty : LocalFilePreviewHelper.FormatFileSize(sizeBytes);
        if (isDirectory)
        {
            BadgeGlyph = string.Empty;
            BadgeColorBrush = Brushes.Transparent;
        }
        else
        {
            var badge = KryonDesk.Core.Markdown.FileTypeBadgeHelper.Resolve(name);
            BadgeGlyph = badge.Glyph;
            BadgeColorBrush = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush(badge.ColorHex, Brushes.LightGray);
        }
    }
}

public sealed class NotificationSoundOptionViewModel(NotificationSoundDefinition definition)
{
    public NotificationSoundDefinition Definition { get; } = definition;
    public string Id => Definition.Id;
    public string DisplayName => Definition.DisplayName;
    public string Subtitle => Definition.Subtitle;
}

public sealed partial class ConversationListItemViewModel : ObservableObject
{
    public ConversationRecord Record { get; }

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _relativeTime = string.Empty;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isPinned;

    public string Id => Record.Id;
    public string? ProjectId => Record.ProjectId;
    public IBrush PinIconBrush => SolidColorBrush.Parse(IsPinned ? "#60a5fa" : "#666672");
    public string PinTooltip => IsPinned ? "Unpin conversation" : "Pin conversation";
    public string PinMenuHeader => IsPinned ? "Unpin Conversation" : "Pin Conversation";

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinIconBrush));
        OnPropertyChanged(nameof(PinTooltip));
        OnPropertyChanged(nameof(PinMenuHeader));
    }

    public ConversationListItemViewModel(ConversationRecord record)
    {
        Record = record;
        Refresh();
    }

    public void Refresh()
    {
        Title = string.IsNullOrWhiteSpace(Record.Title) ? "New Conversation" : Record.Title;
        IsPinned = Record.IsPinned;
        var span = DateTimeOffset.UtcNow - Record.UpdatedAt;
        RelativeTime = span.TotalMinutes < 1 ? "now"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours}h"
            : $"{(int)span.TotalDays}d";
    }
}

public sealed partial class ProjectGroupViewModel : ObservableObject
{
    public ProjectItem Project { get; }

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isPinned;
    public System.Collections.ObjectModel.ObservableCollection<ConversationListItemViewModel> Conversations { get; } = [];

    public string Subtitle => Project.HostMode == HostMode.Ssh ? "SSH" : "This computer";
    public string DisplayHeader => Project.Name;
    public string ExpandChevronIcon => IsExpanded ? "chevron-down" : "chevron-right";
    public string FolderIcon => IsExpanded ? "folder-open" : "folder";
    public IBrush PinIconBrush => SolidColorBrush.Parse(IsPinned ? "#60a5fa" : "#666672");
    public string PinTooltip => IsPinned ? "Unpin project" : "Pin project";
    public string PinMenuHeader => IsPinned ? "Unpin Project" : "Pin Project";

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandChevronIcon));
        OnPropertyChanged(nameof(FolderIcon));
    }

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinIconBrush));
        OnPropertyChanged(nameof(PinTooltip));
        OnPropertyChanged(nameof(PinMenuHeader));
    }

    public ProjectGroupViewModel(ProjectItem project)
    {
        Project = project;
        IsPinned = project.IsPinned;
    }
}

public sealed partial class ProviderEditorViewModel : ObservableObject
{
    private readonly Action<ProviderEditorViewModel>? _onEnabledToggled;
    private readonly bool _isInitialized;

    public ProviderConfig Config { get; }

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private ProviderKind _kind;
    [ObservableProperty] private string _baseUrl = string.Empty;
    [ObservableProperty] private string _apiKeyInput = string.Empty;
    [ObservableProperty] private string _organizationId = string.Empty;
    [ObservableProperty] private string _defaultModel = string.Empty;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _statusColorHex = "#9a9aa6";
    [ObservableProperty] private bool _isBusy;

    public IBrush StatusBrush => SolidColorBrush.Parse(string.IsNullOrWhiteSpace(StatusColorHex) ? "#9a9aa6" : StatusColorHex);

    partial void OnStatusColorHexChanged(string value) => OnPropertyChanged(nameof(StatusBrush));

    public bool HasSavedKey => Config.HasApiKey;
    public bool IsGitHubCopilot => Kind == ProviderKind.GitHubModels;
    public string KeyHint => Config.HasApiKey ? "Saved (DPAPI) — enter new key" : (IsGitHubCopilot ? "Fine-Grained PAT (github_pat_...)" : "Not configured");
    public string KeyLabel => IsGitHubCopilot ? "GitHub Fine-Grained PAT (PAT-only)" : "API Key / GitHub PAT";
    public int ModelCount => Config.CachedModels.Count;
    public string KindLabel => Kind switch
    {
        ProviderKind.AntigravityCli => "agy acp",
        ProviderKind.GitHubModels => "Copilot CLI",
        ProviderKind.CustomOpenAi => "Custom API",
        _ => Kind.ToString()
    };

    public ProviderEditorViewModel(ProviderConfig config, Action<ProviderEditorViewModel>? onEnabledToggled = null)
    {
        Config = config;
        _onEnabledToggled = onEnabledToggled;
        Name = config.Name;
        Kind = config.Kind;
        BaseUrl = config.BaseUrl;
        OrganizationId = config.OrganizationId;
        DefaultModel = config.DefaultModel;
        Enabled = config.Enabled;
        StatusText = config.Enabled
            ? (config.HasApiKey ? "Key configured" : "Awaiting API key")
            : "Disabled";
        StatusColorHex = config.Enabled
            ? (config.HasApiKey ? "#34d399" : "#9a9aa6")
            : "#666672";
        _isInitialized = true;
    }

    partial void OnEnabledChanged(bool value)
    {
        if (!_isInitialized)
        {
            return;
        }
        _onEnabledToggled?.Invoke(this);
    }

    public void NotifyKeyUpdated()
    {
        OnPropertyChanged(nameof(HasSavedKey));
        OnPropertyChanged(nameof(KeyHint));
        OnPropertyChanged(nameof(ModelCount));
    }
}

public sealed class AutocompleteSuggestion
{
    public string Kind { get; set; } = "@"; // @ or /
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string InsertValue { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string IconName { get; set; } = "file";
}

public sealed partial class PendingApprovalViewModel : ObservableObject
{
    public string ToolName { get; set; } = string.Empty;
    public string ArgumentsPreview { get; set; } = string.Empty;
    public string RiskLabel { get; set; } = "File Write";
    public TaskCompletionSource<KryonDesk.Core.Agent.ToolApprovalDecision> Tcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed partial class EffortOptionViewModel : ObservableObject
{
    public ThinkingEffort Effort { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class ModelListItemViewModel : ObservableObject
{
    public ModelDescriptor Model { get; }

    [ObservableProperty] private ThinkingEffort _activeEffort;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _displayNameOverride = string.Empty;
    [ObservableProperty] private string _secondaryLabelOverride = string.Empty;

    public bool IsOrchestratorGroup { get; init; }
    public bool IsSubModel { get; init; }
    public System.Collections.ObjectModel.ObservableCollection<ModelListItemViewModel> SubModels { get; } = [];

    public string DisplayName => !string.IsNullOrWhiteSpace(DisplayNameOverride) ? DisplayNameOverride : Model.DisplayName;
    public string ModelId => Model.Id;
    public string ProviderId => Model.ProviderId;
    public string ProviderName => Model.ProviderName;
    public ProviderKind ProviderKind => Model.ProviderKind;
    public bool SupportsReasoning => Model.SupportsReasoning;
    public string EffortDetectionNote => Model.EffortDetectionNote;
    public IReadOnlyList<ThinkingEffort> SupportedEfforts => Model.SupportedEfforts;
    public bool HasMultipleEfforts => SupportedEfforts.Count > 1;
    public bool ShowChevron => IsOrchestratorGroup || HasMultipleEfforts;
    public bool ShowIcon => !IsOrchestratorGroup;

    public string ActiveEffortLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SecondaryLabelOverride))
            {
                return SecondaryLabelOverride;
            }
            if (!HasMultipleEfforts && ActiveEffort == ThinkingEffort.Standard)
            {
                return string.Empty;
            }
            return KryonDesk.Core.Providers.ModelEffortDetector.GetDisplayLabel(ActiveEffort);
        }
    }

    public bool HasActiveEffortLabel => !string.IsNullOrWhiteSpace(ActiveEffortLabel);

    public string IconName
    {
        get
        {
            var probe = $"{Model.Id} {DisplayName}".ToLowerInvariant();
            if (probe.Contains("claude")) return "claude";
            if (Model.Id.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "bot";
            if (probe.Contains("gemini") || probe.Contains("neon") || probe.Contains("carbon") || probe.Contains("helium") || probe.Contains("hydrogen"))
            {
                return "gemini";
            }
            return "sparkles";
        }
    }

    public IBrush IconBrush
    {
        get
        {
            var probe = $"{Model.Id} {DisplayName}".ToLowerInvariant();
            if (probe.Contains("claude")) return SolidColorBrush.Parse("#D97757");
            if (probe.Contains("gemini") || probe.Contains("neon") || probe.Contains("carbon") || probe.Contains("helium") || probe.Contains("hydrogen"))
            {
                return SolidColorBrush.Parse("#3689FF");
            }
            return SolidColorBrush.Parse("#a78bfa");
        }
    }

    public ModelListItemViewModel(ModelDescriptor model, ThinkingEffort activeEffort, bool isSelected)
    {
        Model = model;
        ActiveEffort = activeEffort;
        IsSelected = isSelected;
    }

    partial void OnActiveEffortChanged(ThinkingEffort value)
    {
        OnPropertyChanged(nameof(ActiveEffortLabel));
        OnPropertyChanged(nameof(HasActiveEffortLabel));
    }

    partial void OnSecondaryLabelOverrideChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveEffortLabel));
        OnPropertyChanged(nameof(HasActiveEffortLabel));
    }
}

public sealed class AgyQuotaBucketViewModel
{
    public string Label { get; init; } = string.Empty;
    public string ResetLabel { get; init; } = string.Empty;
    public bool HasResetLabel => !string.IsNullOrWhiteSpace(ResetLabel);
    public string RemainingText { get; init; } = string.Empty;
    public double RemainingRatio { get; init; }
    public IBrush RemainingTextBrush { get; init; } = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush("#9a9aa6", Brushes.LightGray);
    public IBrush RingBrush { get; init; } = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush("#34d399", Brushes.LightGray);

    public static AgyQuotaBucketViewModel FromModel(AgyQuotaBucket bucket) => new()
    {
        Label = bucket.Label,
        ResetLabel = bucket.ResetLabel,
        RemainingText = bucket.RemainingText,
        RemainingRatio = bucket.RemainingRatio,
        RemainingTextBrush = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush(bucket.RemainingTextColorHex, Brushes.LightGray),
        RingBrush = KryonDesk.App.Controls.CodeSyntaxHighlighter.GetCachedBrush(bucket.RingColorHex, Brushes.LightGray)
    };
}

public sealed class AgyQuotaGroupViewModel
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public System.Collections.ObjectModel.ObservableCollection<AgyQuotaBucketViewModel> Buckets { get; } = [];

    public static AgyQuotaGroupViewModel FromModel(AgyQuotaGroup group)
    {
        var vm = new AgyQuotaGroupViewModel
        {
            Name = group.Name,
            Description = group.Description
        };
        foreach (var b in group.Buckets)
        {
            vm.Buckets.Add(AgyQuotaBucketViewModel.FromModel(b));
        }
        return vm;
    }
}

// Item multi-akun Google Antigravity CLI di tab Settings -> Accounts
public sealed partial class AgyAccountItemViewModel : ObservableObject
{
    public AgyAccountProfile Profile { get; }

    [ObservableProperty] private string _label = string.Empty;
    [ObservableProperty] private string _email = string.Empty;
    [ObservableProperty] private string _planLabel = "Antigravity CLI";
    [ObservableProperty] private bool _isAuthenticated;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Not signed in";
    [ObservableProperty] private string _statusColorHex = "#9a9aa6";

    public string Id => Profile.Id;
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Email) ? Email : (string.IsNullOrWhiteSpace(Label) ? Id : Label);
    public string Subtitle => IsAuthenticated
        ? $"{PlanLabel} · Isolated profile ({Id})"
        : $"Not signed in · Isolated profile ({Id})";
    public bool CanSetActive => !IsActive && !IsBusy;
    public IBrush StatusBrush => SolidColorBrush.Parse(string.IsNullOrWhiteSpace(StatusColorHex) ? "#9a9aa6" : StatusColorHex);
    public IBrush CardBorderBrush => SolidColorBrush.Parse(IsActive ? "#3b82f6" : "#24242c");
    public IBrush CardBackground => SolidColorBrush.Parse(IsActive ? "#161b29" : "#111116");

    public AgyAccountItemViewModel(AgyAccountProfile profile, bool isActive)
    {
        Profile = profile;
        Label = profile.Label;
        Email = profile.Email;
        PlanLabel = string.IsNullOrWhiteSpace(profile.PlanLabel) ? "Antigravity CLI" : profile.PlanLabel;
        IsAuthenticated = profile.IsAuthenticated;
        IsActive = isActive;
        StatusText = profile.IsAuthenticated
            ? "Signed in"
            : "Not signed in";
        StatusColorHex = profile.IsAuthenticated ? "#34d399" : "#fbbf24";
    }

    partial void OnEmailChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnLabelChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(Subtitle));
    }

    partial void OnPlanLabelChanged(string value) => OnPropertyChanged(nameof(Subtitle));
    partial void OnIsAuthenticatedChanged(bool value) => OnPropertyChanged(nameof(Subtitle));
    partial void OnStatusColorHexChanged(string value) => OnPropertyChanged(nameof(StatusBrush));

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSetActive));
        OnPropertyChanged(nameof(CardBorderBrush));
        OnPropertyChanged(nameof(CardBackground));
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSetActive));
}

// Item multi-akun GitHub Copilot (Fine-Grained PAT) di tab Settings -> Accounts
public sealed partial class CopilotAccountItemViewModel : ObservableObject
{
    public CopilotAccountProfile Profile { get; }

    [ObservableProperty] private string _label = string.Empty;
    [ObservableProperty] private string _accountLogin = string.Empty;
    [ObservableProperty] private string _planLabel = "GitHub Copilot";
    [ObservableProperty] private string _patInput = string.Empty;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _statusColorHex = "#9a9aa6";

    public string Id => Profile.Id;
    public bool HasSavedPat => Profile.HasPat;
    public string DisplayTitle => !string.IsNullOrWhiteSpace(AccountLogin)
        ? $"{Label} (@{AccountLogin})"
        : (string.IsNullOrWhiteSpace(Label) ? Id : Label);
    public string Subtitle => HasSavedPat
        ? $"{PlanLabel} · DPAPI-encrypted PAT"
        : "No PAT configured";
    public string KeyHint => HasSavedPat
        ? "Saved (DPAPI) — enter new PAT"
        : "Paste Fine-Grained PAT (github_pat_...)";
    public bool CanSetActive => !IsActive && !IsBusy;
    public IBrush StatusBrush => SolidColorBrush.Parse(string.IsNullOrWhiteSpace(StatusColorHex) ? "#9a9aa6" : StatusColorHex);
    public IBrush CardBorderBrush => SolidColorBrush.Parse(IsActive ? "#3b82f6" : "#24242c");
    public IBrush CardBackground => SolidColorBrush.Parse(IsActive ? "#161b29" : "#111116");

    public CopilotAccountItemViewModel(CopilotAccountProfile profile, bool isActive)
    {
        Profile = profile;
        Label = string.IsNullOrWhiteSpace(profile.Label) ? "GitHub Account" : profile.Label;
        AccountLogin = profile.AccountLogin;
        PlanLabel = string.IsNullOrWhiteSpace(profile.PlanLabel) ? "GitHub Copilot" : profile.PlanLabel;
        IsActive = isActive;
        StatusText = profile.HasPat ? "PAT configured" : "Awaiting Fine-Grained PAT";
        StatusColorHex = profile.HasPat ? "#34d399" : "#fbbf24";
    }

    public void NotifyPatUpdated()
    {
        OnPropertyChanged(nameof(HasSavedPat));
        OnPropertyChanged(nameof(KeyHint));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(DisplayTitle));
    }

    partial void OnLabelChanged(string value) => OnPropertyChanged(nameof(DisplayTitle));
    partial void OnAccountLoginChanged(string value) => OnPropertyChanged(nameof(DisplayTitle));
    partial void OnPlanLabelChanged(string value) => OnPropertyChanged(nameof(Subtitle));
    partial void OnStatusColorHexChanged(string value) => OnPropertyChanged(nameof(StatusBrush));

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSetActive));
        OnPropertyChanged(nameof(CardBorderBrush));
        OnPropertyChanged(nameof(CardBackground));
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanSetActive));
}

public sealed partial class ProviderModelGroupViewModel : ObservableObject
{
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public ProviderKind ProviderKind { get; set; }
    public int TotalCount { get; set; }

    [ObservableProperty] private bool _isExpanded = true;

    public System.Collections.ObjectModel.ObservableCollection<ModelListItemViewModel> Models { get; } = [];

    public string HeaderCountText => $"{Models.Count}";
    public string ChevronIcon => IsExpanded ? "chevron-down" : "chevron-right";

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ChevronIcon));
    }
}

public sealed class ProviderUsageHoverItem
{
    public string ProviderName { get; set; } = string.Empty;
    public string RequestsText { get; set; } = "0 req";
    public string TokensText { get; set; } = "0 tok";
    public string CostText { get; set; } = "$0.0000";
    public double UsageRatio { get; set; }
}

// Item pilihan titik /rewind & /undo dalam modal Rewind Conversation
public sealed partial class RewindCheckpointViewModel : ObservableObject
{
    public RewindCheckpoint Checkpoint { get; }

    [ObservableProperty] private bool _isSelected;

    public int MessageIndex => Checkpoint.MessageIndex;
    public int TurnNumber => Checkpoint.TurnNumber;
    public string TurnBadge => $"#{Checkpoint.TurnNumber}";
    public string PromptPreview => Checkpoint.PromptPreview;
    public int MessagesToRemove => Checkpoint.MessagesToRemove;
    public int RevertibleFileCount => Checkpoint.RevertibleFileCount;
    public int BinaryFileCount => Checkpoint.BinaryFileCount;
    public bool HasAffectedFiles => RevertibleFileCount > 0 || BinaryFileCount > 0;
    public string RelativeTimeText => Checkpoint.Timestamp.ToLocalTime().ToString("HH:mm");

    public string FileImpactSummary
    {
        get
        {
            var parts = new List<string> { $"{MessagesToRemove} {(MessagesToRemove == 1 ? "message" : "messages")}" };
            if (RevertibleFileCount > 0)
            {
                parts.Add($"{RevertibleFileCount} {(RevertibleFileCount == 1 ? "file" : "files")} changed");
            }
            if (BinaryFileCount > 0)
            {
                parts.Add($"{BinaryFileCount} binary");
            }
            return string.Join(" · ", parts);
        }
    }

    private static readonly ImmutableSolidColorBrush SelectedRowBg = new(Color.Parse("#1d2436"));
    private static readonly ImmutableSolidColorBrush UnselectedRowBg = new(Color.Parse("#121217"));
    private static readonly ImmutableSolidColorBrush SelectedRowBorder = new(Color.Parse("#3b82f6"));
    private static readonly ImmutableSolidColorBrush UnselectedRowBorder = new(Color.Parse("#24242c"));

    public IBrush RowBackground => IsSelected ? SelectedRowBg : UnselectedRowBg;
    public IBrush RowBorderBrush => IsSelected ? SelectedRowBorder : UnselectedRowBorder;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(RowBorderBrush));
    }

    public RewindCheckpointViewModel(RewindCheckpoint checkpoint)
    {
        Checkpoint = checkpoint;
    }
}

// Item pilihan font aplikasi pada Settings -> General & Agent dengan pratinjau langsung memakai jenis hurufnya sendiri
public sealed class AppFontOptionViewModel
{
    public AppFontDefinition Definition { get; }
    public string FamilyName => Definition.FamilyName;
    public string DisplayName => Definition.DisplayName;
    public string Subtitle => Definition.Subtitle;
    public FontFamily PreviewFontFamily { get; }

    public AppFontOptionViewModel(AppFontDefinition definition, FontFamily previewFontFamily)
    {
        Definition = definition;
        PreviewFontFamily = previewFontFamily;
    }

    public override string ToString() => DisplayName;
}

public sealed class IconColorModeOptionViewModel(IconColorModeDefinition definition)
{
    public IconColorModeDefinition Definition { get; } = definition;
    public IconColorMode Mode => Definition.Mode;
    public string Id => Definition.Id;
    public string DisplayName => Definition.DisplayName;
    public string Subtitle => Definition.Subtitle;
    public override string ToString() => DisplayName;
}

// Item baris turn di dalam menu hover kapsul/pill navigasi chat (gaya Antigravity)
public sealed partial class ChatTurnNavMenuItemViewModel : ObservableObject
{
    private static readonly IBrush ActiveRowBg = new ImmutableSolidColorBrush(Color.Parse("#1c2233"));
    private static readonly IBrush ActiveTitleBrush = new ImmutableSolidColorBrush(Color.Parse("#f3f4f6"));
    private static readonly IBrush NormalTitleBrush = new ImmutableSolidColorBrush(Color.Parse("#d4d4d8"));

    public ChatTurnSummary Summary { get; }
    public int TurnNumber => Summary.TurnNumber;
    public string UserMessageId => Summary.UserMessageId;
    public int UserMessageIndex => Summary.UserMessageIndex;
    public string PromptTitle => Summary.PromptTitle;
    public string TimeText => Summary.Timestamp.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
    public string AccessibleName => $"Jump to turn {TurnNumber}: {PromptTitle} ({TimeText})";

    [ObservableProperty] private bool _isActive;

    public IBrush ActiveRowBackground => IsActive ? ActiveRowBg : Brushes.Transparent;
    public IBrush TitleBrush => IsActive ? ActiveTitleBrush : NormalTitleBrush;
    public FontWeight TitleWeight => IsActive ? FontWeight.SemiBold : FontWeight.Normal;

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ActiveRowBackground));
        OnPropertyChanged(nameof(TitleBrush));
        OnPropertyChanged(nameof(TitleWeight));
    }

    public ChatTurnNavMenuItemViewModel(ChatTurnSummary summary)
    {
        Summary = summary;
    }
}

// Item titik / kapsul lonjong navigasi turn di sisi kiri ChatView (gaya Antigravity)
public sealed partial class ChatTurnNavDotViewModel : ObservableObject
{
    private static readonly IBrush ActiveBrush = new ImmutableSolidColorBrush(Color.Parse("#f3f4f6"));
    private static readonly IBrush HoverBrush = new ImmutableSolidColorBrush(Color.Parse("#d4d4d8"));
    private static readonly IBrush InactiveBrush = new ImmutableSolidColorBrush(Color.Parse("#4a4a55"));

    public ChatTurnNavNode Node { get; }
    public bool IsGroup => Node.IsGroup;
    public IReadOnlyList<ChatTurnNavMenuItemViewModel> Turns { get; }
    public ChatTurnSummary Summary => Node.Turns[0];
    public string GroupTitle => Node.GroupTitle;
    public string GroupSubtitle => Node.GroupSubtitle;
    public int TurnNumber => Summary.TurnNumber;
    public int TotalTurns => Summary.TotalTurns;
    public string UserMessageId => Summary.UserMessageId;
    public int UserMessageIndex => Summary.UserMessageIndex;
    public string LastUserMessageId => Node.Turns[^1].UserMessageId;
    public string PromptTitle => Summary.PromptTitle;
    public string AssistantSnippet => Summary.AssistantSnippet;
    public bool HasAssistantSnippet => !string.IsNullOrWhiteSpace(Summary.AssistantSnippet);
    public string CounterText => $"{Summary.TurnNumber} of {Summary.TotalTurns}";
    public string TimeText => Summary.Timestamp.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
    public string AccessibleName => IsGroup
        ? $"{GroupTitle} ({GroupSubtitle})"
        : $"Jump to turn {TurnNumber} of {TotalTurns}: {PromptTitle}";

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isHovered;

    public IBrush DotBrush => IsActive ? ActiveBrush : (IsHovered ? HoverBrush : InactiveBrush);
    public double DotWidth => IsGroup ? (IsActive || IsHovered ? 6.0 : 4.5) : (IsActive || IsHovered ? 6.5 : 5.0);
    public double DotHeight => IsGroup ? Math.Clamp(13.0 + Math.Min(Turns.Count, 20) * 0.35, 14.0, 20.0) : (IsActive || IsHovered ? 6.5 : 5.0);
    public CornerRadius DotCornerRadius => IsGroup ? new CornerRadius(3) : new CornerRadius(4);
    public ChatTurnNavMenuItemViewModel ActiveOrFirstTurn => Turns.FirstOrDefault(t => t.IsActive) ?? Turns[0];

    public bool ContainsMessageId(string? userMessageId)
    {
        if (string.IsNullOrWhiteSpace(userMessageId))
        {
            return false;
        }

        for (var i = 0; i < Turns.Count; i++)
        {
            if (string.Equals(Turns[i].UserMessageId, userMessageId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool UpdateActiveMessageId(string? userMessageId)
    {
        var anyMatched = false;
        for (var i = 0; i < Turns.Count; i++)
        {
            var matched = !string.IsNullOrWhiteSpace(userMessageId) &&
                          string.Equals(Turns[i].UserMessageId, userMessageId, StringComparison.Ordinal);
            if (Turns[i].IsActive != matched)
            {
                Turns[i].IsActive = matched;
            }
            if (matched)
            {
                anyMatched = true;
            }
        }

        if (IsActive != anyMatched)
        {
            IsActive = anyMatched;
        }

        return anyMatched;
    }

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(DotBrush));
        OnPropertyChanged(nameof(DotWidth));
        OnPropertyChanged(nameof(DotHeight));
    }

    partial void OnIsHoveredChanged(bool value)
    {
        OnPropertyChanged(nameof(DotBrush));
        OnPropertyChanged(nameof(DotWidth));
        OnPropertyChanged(nameof(DotHeight));
    }

    public ChatTurnNavDotViewModel(ChatTurnNavNode node)
    {
        Node = node;
        Turns = node.Turns.Select(t => new ChatTurnNavMenuItemViewModel(t)).ToList();
    }
}

// Item rincian biaya & pemakaian token BYOK per project di Settings -> Token Usage
public sealed class ProjectCostBreakdownViewModel
{
    public string ProjectName { get; init; } = string.Empty;
    public string RequestsText { get; init; } = "0 req";
    public string TokensText { get; init; } = "0 tok";
    public string TotalCostText { get; init; } = "$0.0000";
    public string MonthlyCostText { get; init; } = "$0.0000";
    public double ShareRatio { get; init; }
    public string SharePercentText { get; init; } = "0%";
}

// Opsi dropdown mata uang tampilan untuk estimasi biaya BYOK
public sealed class CurrencyOptionViewModel
{
    public required KryonDesk.Core.Providers.CurrencyDefinition Definition { get; init; }
    public string Code => Definition.Code;
    public string DisplayName => $"{Definition.Code} ({Definition.Symbol.Trim()}) — {Definition.Name}";
    public string Country => Definition.Country;
    public override string ToString() => DisplayName;
}

// Baris ringkasan pemakaian per model dengan biaya terkonversi ke mata uang aktif
public sealed class UsageEntryDisplayViewModel
{
    public string ModelId { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string MetaText { get; init; } = string.Empty;
    public string CostText { get; init; } = "$0.0000";
}
