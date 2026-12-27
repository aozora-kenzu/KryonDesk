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
        ChatMessageWindowHelper.ClearAndDispose(Attachments);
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
                ("/rewind", "Rewind conversation & files to an earlier turn (Esc×2)", "undo"),
                ("/undo", "Undo recent turn(s) — alias for /rewind", "undo"),
                ("/clear", "Clear active conversation", "trash"),
                ("/diff", "Open Diff Review panel", "file-edit"),
                ("/git", "Attach active Git diff", "git-branch"),
                ("/workbench", "Open Interactive Git Workbench panel", "git-commit"),
                ("/terminal", "Open Built-in Terminal panel", "terminal"),
                ("/swarm", "Open Multi-Agent Swarm (parallel worktrees)", "git-fork"),
                ("/usage", "View token usage & live quotas", "chart-column"),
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

}
