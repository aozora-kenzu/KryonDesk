# Changelog

All notable changes to **KryonDesk** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.2.1] - 2027-01-02
Comprehensive code audit, responsive UI polish & state sync fixes.

### Changed
- **Responsive Layout & Frameless Window Polish (`MainWindow.axaml`, `MainWindow.axaml.cs`, `ChatView.axaml`, `AntigravityDarkTheme.axaml`, `WorkspaceLayoutClamper`, secondary views):** Added `OffScreenMargin` padding and adjusted titlebar window button height (`37px`) to prevent 4-edge clipping when maximized, fixed mixed-DPI multi-monitor window save/restore coordinates, enforced `WorkspaceLayoutClamper` bounds across drag/double-click/programmatic panel resizes, enabled active navigation/conversation highlights (`Classes.Active`) and scrollbar thumb hover/pressed feedback, wrapped ChatView Empty State in a `ScrollViewer`, replaced rigid horizontal rows with `Grid`/`WrapPanel` ellipsis layouts, added horizontal scroll on the Side Panel tab strip, backdrop click-to-close on modals, and responsive reflow across `Automations`, `Plugins`, `Editor`, and `Swarm` views.

### Fixed
- **ChatView Sync, Hover Popups, Lightbox & Streaming Pacer (`ChatView.axaml`, `ChatView.axaml.cs`, `MainWindowViewModel.ChatSession`, `MarkdownView`):** Moved the Image Lightbox overlay to `MainWindow` so it works from Side Panel `Files` without trapping global shortcuts across views, reset turn-nav previews/scroll state on conversation switch and `+ New Conversation`, added missing version guards on hover popup and scroll-button hide timers, closed popups when searching/scrolling the model list, added `Tab` autocomplete acceptance with end-of-text caret placement, marked failed turns with `IsError = true`, aligned streaming pacer with `AppAnimationPolicy.ShouldAnimate(ReducedMotion)`, persisted `RightPanelVisible` for slash commands (`/diff`, `/workbench`, `/terminal`), and synced `_appliedAppearanceSignature` during `MarkdownView.Rebuild()`.
- **Settings, Updater Buttons, Accounts & Provider Synchronization (`MainWindowViewModel`, `MainWindowViewModel.SettingsAndUsage`, `MainWindowViewModel.AutomationsAndPlugins`, `MainWindowViewModel.Accounts`, `MainWindowViewModel.Copilot`):** Fixed `Check for Updates` / `Check Update` buttons being permanently disabled by switching to parameterless commands with `CanCheckForUpdates`/`CanInstallUpdate` guards, prevented `ReducedMotion` from resetting during startup/restore via `_suppressSettingsPersist`, auto-saved `AutoCheckUpdates` and reverted unsaved form inputs when closing Settings without saving, preserved custom chat appearance presets on `SaveGeneralSettings`, refreshed `Accounts`/`Usage` when reopening the same Settings tab, stopped currency changes from re-triggering budget alerts, reloaded CLI quotas after backup restore, added `IsBusy` guards & `ClearProviderKey` notifications, fixed `TestCopilotAccountAsync`/`RemoveAgyAccount` & PATH sync, and aligned `SelectedProvider` when `RefreshAvailableModels` falls back across providers.
- **Workspace Isolation, Editor, Swarm, Workbench, Automations & Connectors (`MainWindowViewModel.Workspace`, `Navigation`, `FileViewer`, `Swarm`, `Workbench`, `Connectors`, `ConnectorViewModels`, `FilePreviewEditorControl`, loaders):** Preserved `ProjectId` when creating standalone conversations, cleared stale `WorktreePath`/`GitBranch` on project switch, closed Quick Search on conversation open and prevented empty/self-loop navigation history entries, added binary/image notifications when switching to Full Editor, deferred off-screen syntax re-highlighting and cached loader animation checks, scoped Swarm Apply/Cleanup to each card's `SourceWorkspaceRoot` with run-version guards and busy locking, added Terminal generation guards and Git Workbench auto-refresh, eliminated `GetAutomationsSnapshot()` exit deadlock with per-task running guards and safe cancellation, added `CanDisconnect` for Custom MCP with search filtering, cancelled in-flight OAuth/tests on exit, and cleaned up CTS instances on `Dispose()`.

## [2.2.0] - 2026-12-29
Side Panel image overview, activity-based ACP timeout & cleaner streaming.

### Added
- **Interactive Image Overview in Side Panel `Files` & Full `Editor` (`LocalFilePreviewHelper`, `OpenedFileTabViewModel`, `MainWindowViewModel.FileViewer`, `MainWindow.axaml`, `EditorView.axaml`):** Added native preview support for `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.bmp`, and `.ico` files (up to 25 MB via non-locking `FileShare.ReadWrite`) featuring format badges, pixel dimensions (`W × H px`), Fit/Zoom controls (`−`, `Fit/%`, `+`, `1:1`), Lightbox inspection from Chat View, Refresh and `/rewind` sync, plus leak-free `Bitmap` disposal (`IDisposable`).

### Changed
- **Cleaner Antigravity-Style Streaming Indicator (`ChatView.axaml`, `UiModels.cs`):** Removed the redundant `"Streaming..."` text row and `OrbitingDotsLoader` displayed beneath actively streaming assistant prose, keeping the `"Thinking..."` placeholder, composer busy bar, and red **Stop** button intact.

### Fixed
- **Long-Running ACP `session/prompt` Timeouts (`AcpActivityTimeout`, `AgyAcpClient`, `CopilotAcpClient`):** Replaced the fixed 900s wall-clock timeout on `session/prompt` with an activity-based timeout watcher that resets on every inbound ACP JSON event, pauses cleanly while awaiting user permission approval, enforces a 15-minute inactivity threshold, and applies a 3-hour total safety cap so large multi-step agent tasks complete without premature interruption.

## [2.1.9] - 2026-12-27
Hybrid file editor, live Appearance themes, rewind fixes & icon polish.

### Added
- **Hybrid File Editor (`EditorView.axaml`, `MainWindow.axaml`, `MainWindowViewModel.FileViewer`, `LocalFilePreviewHelper`, `FilePreviewEditorControl`):** Added inline editing with `Edit`, `Save` (`Ctrl+S`), and `Revert` directly inside the Side Panel **`Files`** tab alongside a dedicated full **`Editor`** view in the sidebar, complete with dirty-tab close confirmation, atomic BOM/newline-preserving writes, and automatic Git Workbench refresh on save.
- **Settings → Appearance Tab & Live Chat View Themes (`ChatAppearanceCatalog`, `AppChatAppearanceManager`, `MainWindowViewModel.Appearance`, `MainWindow.axaml`):** Added a dedicated **`Appearance`** tab moving **Application Font**, **Chat View Font Size**, and **Icon Color Style** out of `General & Agent`, introducing 8 built-in Chat View color presets (including **Cloudflare Dark** and **Cloudflare Dark v2**), Bold text weight (`Medium`–`ExtraBold`) & color controls, 11 per-element hex/swatch pickers, named user-saved Custom Presets (create/update/delete in `data/settings.json`), and a **Live Chat View Preview** card.

### Changed
- **Compact Composer & Empty-State Context Pills (`ChatView.axaml`, `AntigravityDarkTheme.axaml`):** Compacted the floating Composer padding, margins, pill spacing, and button sizing while scoping the top context pill row (`Host` / `Project` / `Branch`) to appear only when the chat view is empty.
- **Hugeicons Icon Audit & Refresh (`Assets/Icons/*.svg`, `IconColorModeCatalog`, `ChatView.axaml`, `MainWindow.axaml`, `EditorView.axaml`, `MainWindowViewModel.Composer`):** Added official Hugeicons SVGs for `chart-column` (Usage), `undo` (Rewind/Revert), `text-wrap` (Word Wrap), `save` (Save), `full-screen` (Full Editor), `notification` (Test Notification), `upload` (Restore Backup), and `paint-board` (Appearance) with semantic color mappings.
- **Hover-Only External Link Underlines (`MarkdownInlineEngine`, `AppChatAppearanceManager`):** External URLs/links in Chat View now display crisp accent-tinted underlines only while hovered (`HoverLinkUnderlinePen`), matching the active theme without text reflow.

### Fixed
- **Side Panel Terminal Process-Tree Stop (`InteractiveTerminalService`, `MainWindowViewModel.Workbench`, `MainWindowViewModel`):** Fixed running server commands (such as `npm start` spawning `node.exe`) remaining alive after clicking **Stop** by terminating nested child process trees with `taskkill.exe /PID /T /F` followed by Win32 Job Object (`KILL_ON_JOB_CLOSE`) cleanup and proper disposal on app exit.
- **Rewind, Undo & Single-File Diff Rollback (`ConversationRewindHelper`, `WorkspaceDiffTracker`, `AgentOrchestrator`, `MainWindowViewModel.Rewind`, `MainWindowViewModel.FileViewer`):** Fixed `/rewind`, `/undo`, and Diff Review file rollback so disk changes are reliably reverted/deleted—fixing `SelectRewindCheckpoint` checkbox reset, pinning pre-turn `SnapshotHeadCommit` SHA and dirty-path tracking, computing BYOK diffs in `finally`, deleting newly added binary files and pruning empty created subdirectories, clearing `ReadOnly` attributes with atomic BOM-preserving writes, and syncing open editor tabs, Git Workbench, and File Browser after rollback.
- **Stuck File-Link Hover Backgrounds (`MarkdownInlineEngine`, `AppChatAppearanceManager`):** Fixed hover highlight pills staying stuck on previously hovered file links by switching `PointerExited` to Avalonia's Direct event, clearing on `DetachedFromVisualTree`, enforcing single-active hover tracking, and harmonizing the hover tint with the active Accent color.
- **True Monochrome vs Colorful Icon Rendering (`SvgIcon`, `Views/*.axaml`):** Fixed `Icon Color Style` so `Default (Monochrome)` genuinely neutralizes all non-brand, non-status, and non-solid-white icons to monochrome (`#a1a1aa`) while `Colorful by Function` applies full semantic colors (including filled `currentColor` icons like `stop.svg`).

## [2.1.8] - 2026-12-26
Responsive chat tables, code wrap/scrollbars, theme tokens & UI refactors.

### Added
- **First-Run Quick Start Onboarding Card (`ChatView.axaml`, `MainWindowViewModel`, `MainWindowViewModel.Accounts`):** Added a lightweight 3-step Quick Start checklist on the empty chat canvas (`NeedsProviderSetup`) guiding new users to connect an AI account or API key, pick a local project/SSH host, and send prompts or launch `/swarm`, updating live as accounts and providers are configured.
- **Code Block Word-Wrap Toggle (`MarkdownCodeBlockRenderer`, `CodeBlockEditorControl`):** Added a per-block **`Wrap` / `Wrapped`** button in the Markdown code header to toggle word-wrapping on long single-line commands directly in place without horizontal scrolling.
- **Keyboard Accessibility Labels (`Views/*.axaml`, `MarkdownCodeBlockRenderer`):** Added `AutomationProperties.Name` across key interactive UI controls, onboarding steps, and code block actions.

### Changed
- **Modular ViewModel & Markdown Renderer Refactoring (`MainWindowViewModel.*.cs`, `Controls/Markdown/*.cs`):** Split `MainWindowViewModel` into focused domain partials (`Navigation`, `Workspace`, `Composer`, `ChatSession`, `SettingsAndUsage`, `AutomationsAndPlugins`, `Copilot`) and extracted `MarkdownView` into dedicated rendering modules (`MarkdownBlockEquality`, `MarkdownInlineEngine`, `MarkdownCodeBlockRenderer`, `MarkdownTableRenderer`) for cleaner maintainability.
- **Antigravity Dark (OLED) Theme Resource Consolidation (`AntigravityDarkTheme.axaml`, `Views/*.axaml`):** Expanded semantic surface, border, and typography brushes in `AntigravityDarkTheme.axaml` and migrated hardcoded hex colors across `MainWindow.axaml`, `ChatView.axaml`, `PluginsView.axaml`, `AutomationsView.axaml`, and `SwarmView.axaml` to `{DynamicResource ...}` tokens.
- **Shared Pooled `HttpClient` Factory (`SharedHttpClientFactory`, `MainWindowViewModel.AutomationsAndPlugins`, `MainWindowViewModel.SettingsAndUsage`):** Replaced ad-hoc `HttpClient` instantiation in automation webhook delivery and live currency rate refreshes with a shared `SocketsHttpHandler`-backed client featuring periodic DNS rotation (`PooledConnectionLifetime = 2m`) and per-call `CancellationToken` timeouts.

### Fixed
- **Responsive Markdown Tables & Non-Overlay Code Scrollbars (`MarkdownTableLayoutHelper`, `MarkdownTableRenderer`, `CodeBlockEditorControl`):** Fixed wide Markdown tables clipping at the right edge of the chat canvas by measuring visible text lengths (ignoring raw `file:///` URLs) so standard tables fit the viewport and wrap cleanly without horizontal scrollbars, while extra-wide tables fall back to non-overlay horizontal scrolling (`AllowAutoHide = false`) with `Shift + MouseWheel` support; forced non-overlay horizontal scrollbars (`AllowAutoHide = false`) and bottom text margin in `CodeBlockEditorControl` so single-line commands are never obscured by floating scrollbars.
- **Safe Attachment & Message Disposal Ordering (`ChatMessageWindowHelper`, `UiModels`, `MainWindowViewModel.Rewind`):** Added `ChatMessageWindowHelper.ClearAndDispose` and idempotent `IsDisposed` guards on `AttachmentViewModel` and `ChatMessageViewModel` so items are removed from UI collections before disposing `Bitmap` thumbnails, preventing disposed-resource access during rewind, session switching, or window trimming.

## [2.1.7] - 2026-12-26
Harden fail-closed shell permissions & idempotent HTTP retry safety.

### Security
- **Fail-Closed Shell Command Classification & ACP Argument Parsing (`PermissionPolicy`, `AgyAcpClient`, `CopilotAcpClient`):** Replaced the fail-open regex denylist in `PermissionPolicy.Classify` with a strict fail-closed tokenizer and read-only command allowlist (`IsSafeCommand`) that requires explicit approval for shell metacharacters, piping/chaining/redirection, subshell/variable expansion, unsafe flags (e.g., `git -c`, `rg --pre`, `dotnet build -p:...`), interpreter execution (`python -c`, `node -e`, `pwsh -c`), scripts, and malformed or empty JSON payloads; updated `AgyAcpClient` and `CopilotAcpClient` to pass raw `argsPreview` JSON directly so Unicode-escaped payloads are decoded before risk evaluation.

### Fixed
- **Idempotency-Aware HTTP Retry Policy (`ResilientHttpHandler`, `OpenAiCompatibleClient`, `AnthropicClient`, `GeminiClient`, `McpClientService`):** Scoped default Polly HTTP retries to safe idempotent read-only methods (`GET`, `HEAD`, `OPTIONS`) so non-idempotent requests (`POST`, `PUT`, `PATCH`, `DELETE`) are never auto-retried without explicit opt-in (`AllowRetryKey`); restricted non-idempotent opt-in AI provider requests to pre-execution rejections (`408`, `429`, `503`) without retrying transport errors (`HttpRequestException`) to prevent duplicate side effects or double-billing, while opting idempotent MCP handshake/discovery calls (`initialize`, `tools/list`) into full transport retry (`AllowTransportRetryKey`).

## [2.1.6] - 2026-12-26
Fix file-viewer crash, grouped turn pills, inline pills & ACP labels.

### Added
- **Grouped Turn Navigation Pills, Interactive Hover Menus & Keyboard Accessibility (`ChatTurnNavigatorHelper`, `UiModels`, `MainWindowViewModel`, `ChatView.axaml`, `ChatView.axaml.cs`):** Automatically clusters older turns into vertical capsule/pill indicators when a conversation exceeds 14 turns (keeping the 9 latest turns as individual dots, capped at 14 rail nodes), displays a scrollable interactive hover menu for grouped pills (`Title`, local date/time range, turn count, clickable `time + prompt` rows), makes single-dot hover highlight cards clickable with a fixed hover-close timer (`_scheduledTurnNavCloseVersion`), and enables full keyboard focus with descriptive `AutomationProperties.Name` labels across rail dots, preview cards, and group menu rows.
- **Dynamic Maximize / Restore Window Icon (`Assets/Icons/window-restore.svg`, `IconColorModeCatalog`, `MainWindow.axaml`, `MainWindow.axaml.cs`):** Added a Hugeicons-style `window-restore` icon (registered for semantic colorful mode) and synced the titlebar Maximize/Restore button's icon, tooltip, and accessible name live with `WindowState`.

### Fixed
- **Side Panel File Viewer Cross-Thread Brush Crash (`MainWindowViewModel.FileViewer`, `UiModels`, `AppIconThemeManager`, `FilePreviewEditorControl`, `MarkdownView`):** Fixed an unhandled `InvalidOperationException` (`Avalonia.Media.Brush.AddRefOnCompositor`) when clicking local file links in chat by returning plain tuples from `Task.Run` in `RefreshFileBrowserAsync`, constructing `FileBrowserEntryViewModel` on the UI thread, and switching shared/static/badge brushes and pens to `ImmutableSolidColorBrush` / `ImmutablePen`.
- **Inline Code Pill Offset Shift After `LineBreak` (`MarkdownView`):** Fixed characters overflowing out of inline code pills (and shifted link hit-test ranges) after soft line breaks by measuring Avalonia's actual `LineBreak` text length (`"\r\n"` on Windows) via `GetLineBreakTextLength()` instead of hardcoding `offset += 1`.
- **Misclassified ACP PowerShell `"Editing"` Labels & Raw Command Summaries (`AgentActivityFormatter`, `CopilotAcpClient`, `AgyAcpClient`):** Centralized ACP tool classification in `ClassifyAcpToolKind` so `execute` commands containing `Write-Output` are classified as `Git`/`Command` instead of `Edit`, expanded `SummarizeCommand` for compound PowerShell pipelines (`git show`, `Select-String`, `Get-Content` with filename extraction, `Get-ChildItem`, and safe fallback `"Ran PowerShell command"`), and added `Checked` / `Searched` → gerund conversions in `FormatLiveAction`.

## [2.1.5] - 2026-12-26
Fix disabled provider restoration & narrow-window composer layout.

### Fixed
- **Disabled Provider Restoration & Model Pairing Guard (`ConversationProviderResolver`, `MainWindowViewModel`, `MainWindowViewModel.Swarm`):** Ensured `LoadConversationIntoView` strictly restores only `Enabled` providers, prevents cross-provider pairing when duplicate `ModelId` values exist, clears stale selections when no enabled providers remain, and validates the active `(Provider, Model)` pair before sending messages or launching Swarm workers.
- **Responsive Composer & Narrow-Window Panel Clamping (`WorkspaceLayoutClamper`, `ChatView.axaml`, `MainWindow.axaml`, `MainWindow.axaml.cs`):** Added automatic side-panel width clamping (minimum Sidebar `200 DIP`, Right Panel `260 DIP`, protected center workspace `420 DIP`) on window resize and panel toggles, converted the top context pill row (`Host` / `Project` / `Git Branch`) to a wrapping `WrapPanel`, and switched the bottom Composer toolbar to a `Grid` layout (`*,Auto`) so the model selector shrinks via `CharacterEllipsis` without crowding or clipping action buttons or the **Send/Stop** button.

## [2.1.4] - 2026-12-26
SFTP browser, Swarm worktrees, chat export, multi-currency, webhooks & backup.

### Added
- **Remote SFTP & Local Workspace File Browser (`SshSessionPool`, `LocalFilePreviewHelper`, `MainWindowViewModel.FileViewer`, `MainWindow.axaml`):** Added a collapsible file explorer inside the Side Panel **`Files`** tab supporting both local project folders and remote `Clouds/SSH` hosts via SFTP with strict POSIX path containment, bounded 1.5 MB previews, binary detection, refresh, and code selection quoting.
- **Conversation Export (`ConversationExportService`, `MainWindow.axaml`, `MainWindow.axaml.cs`):** Added Markdown (`.md`) and standalone Antigravity Dark OLED HTML (`.html`) export with metadata, thought process, task checklist, activity steps, changed files summary, HTML/XSS sanitization, and print styling—accessible from the Titlebar `⋮` menu, sidebar conversation context menu, and `/export [md|html]`.
- **BYOK Cost Analytics, Monthly Budget Alert & 14-Currency Support (`ByokBudgetAnalyticsHelper`, `CurrencyCatalog`, `AppCurrencyManager`, `ProviderRouter`, `MainWindow.axaml`):** Added per-project BYOK token/cost breakdowns, configurable monthly budget & threshold alerts (banner + toast + desktop notification), and a live **Display Currency** selector supporting **14 major currencies** (including **`IDR` / Indonesian Rupiah**) with on-demand USD exchange-rate refresh via `open.er-api.com`.
- **Multi-Agent Swarm / Parallel Git Worktrees (`SwarmModels`, `ParallelSwarmService`, `GitService`, `MainWindowViewModel.Swarm`, `SwarmView.axaml`):** Added a dedicated **`Swarm`** sidebar view and `/swarm` command to run up to 6 concurrent AI workers in isolated `swarm-*` Git worktrees, inspect worker diffs in the Side Panel, safely apply selected worker changes to the main workspace, and clean up temporary worktrees in one click.
- **Advanced Automations: Run History & Encrypted Webhooks (`AutomationModels`, `ExternalWebhookNotifier`, `WorkspaceStore`, `AutomationsView.axaml`):** Added persistent per-task **Run History** expanders (`OK`/`FAIL`, duration, delivery status, summary, `Clear History`) and external notifications for **Telegram Bot**, **Discord Webhook**, and **Custom HTTPS Webhook** (with `Notify only on failure` and `Test` buttons); `WebhookUrl` and `TelegramBotToken` are encrypted via Windows DPAPI and auto-redacted by `SecretRedactor`.
- **Encrypted Portable Backup & Restore (`EncryptedBackupService`, `MainWindow.axaml`, `MainWindow.axaml.cs`):** Added passphrase-based **`.kryonbackup`** export/restore using **AES-256-GCM + PBKDF2-SHA256 (600,000 iterations)**, cross-PC DPAPI secret re-encryption, Zip-Slip protection, and automatic pre-restore config snapshots in `data/backups/`.
- **Support & Donation Links (`sociabuzz.svg`, `github.svg`, `telegram.svg`, `.github/FUNDING.yml`, `docs/assets/donate-sociabuzz.svg`, `MainWindow.axaml`):** Added SociaBuzz donation links (`Donate` row above `Settings` in sidebar, Modal **About** with embedded **SociaBuzz**, **GitHub**, and **Telegram** SVG icons, Titlebar `K ▾` menu, GitHub **Sponsor** button via `.github/FUNDING.yml`, and custom README donation banner).

### Fixed
- **Swarm Options Bar, Status Pills & Theme ToggleSwitch (`SwarmView.axaml`, `AntigravityDarkTheme.axaml`):** Fixed truncated description text and stacked switch label in Swarm's Options Bar with wrapping text and inline layout, vertically centered `Ready` / branch badge pills, and aligned `ToggleSwitch` checked accent with `#2563eb` / `#3b82f6`.
- **Redundant Tooltips Removed (`MainWindow.axaml`, `AutomationsView.axaml`):** Removed `ToolTip.Tip` from text-bearing buttons (`Donate`, `Test`), keeping tooltips strictly on icon-only controls and truncated paths.

## [2.1.3] - 2026-12-25
Fix text truncation and overlap in Git Workbench, Files, Search & flyouts.

### Fixed
- **Text Truncation & Right-Side Overlap Across Lists and Headers (`MainWindow.axaml`, `ChatView.axaml`):** Replaced horizontal `StackPanel` + `DockPanel` layouts (which gave unbounded measure width and disabled `CharacterEllipsis`) with strict `Grid` column layouts (`Auto,*,Auto` / `*,Auto,Auto` / `Auto,*`), `HorizontalScrollBarVisibility="Disabled"`, and full-text hover tooltips across 8 locations: Git Workbench **Recent Commits**, **Staged Changes**, and **Changes** rows; Side Panel **`Files`** breadcrumb bar; **Quick Search (`Ctrl+K`)** result rows; Composer **Project** and **Git Branch** flyout lists; and the **Image Lightbox Preview** header.

### Changed
- **Repository Cleanup:** Removed legacy per-version root changelog files (`CHANGELOG_v1.0.0.md`–`CHANGELOG_v1.0.3.md`), keeping all historical release notes consolidated in `CHANGELOG.md`.

## [2.1.2] - 2026-12-25
Turn nav dots, auto-follow plan card, chat font size, 20 sounds & pill fixes.

### Added
- **Chat Turn Navigation Dots with Hover Preview (`ChatTurnNavigatorHelper`, `ChatTurnNavDotViewModel`, `ChatView.axaml`, `ChatView.axaml.cs`):** Added an Antigravity-style vertical turn minimap rail along the left edge of the chat canvas (shown when a conversation has 2+ turns) featuring floating dark hover preview cards (prompt title, cleaned 3-line assistant snippet, `X of Y` counter, local timestamp), live viewport scroll syncing, and click-to-jump with automatic Reverse Infinite Scroll loading for older turns.
- **Dedicated Live Chat View Font Size Setting (`AppFontCatalog`, `AppFontManager`, `MarkdownView`, `CodeBlockEditorControl`, `MainWindow.axaml`, `ChatView.axaml`):** Added a separate **`Chat View Font Size (Applied Live)`** slider (`10–22 px`, default `13 px`, with one-click `Reset` and live preview) in **Settings → General & Agent** that scales user bubbles, Markdown prose/headings/lists/tables/inline code, chat code blocks, and Task Steps items live without restart while leaving Sidebar, Titlebar, Settings, and Composer typography untouched.
- **Sliding Blocks 2×2 Task Step Loader (`SlidingBlocksLoader`, `ChatView.axaml`):** Added a crisp 60 FPS native Avalonia 3-rounded-squares clockwise sliding 2×2 vector loader for `InProgress` items inside the Task Steps card (respecting `ForceSmoothAnimations`, `ReducedMotion`, ancestor visibility, and live Icon Color Style).
- **14 Additional Built-in Notification Sound Presets (`NotificationSoundCatalog`, `Assets/Sounds/`):** Embedded and registered 14 new WAV presets (`Chime Low`, `Chime Pentatonic`, `Complete`, `Complete Sparkle`, `Complete Warm`, `Gentle Ding`, `Glass Bell`, `Marimba`, `Marimba Bounce`, `Marimba Soft`, `Needs Input`, `Soft Chime`, `Soft Pop`, `Water Drop`), expanding the built-in catalog to **20 embedded WAV presets** plus Windows System Default and portable Custom WAV.

### Changed
- **Auto-Follow & Auto-Collapse Task Steps Card (`ConversationModels`, `UiModels`, `ChatView.axaml`):** Upgraded the Plan Checklist to a chronological `AssistantSegmentKind.Plan` segment that automatically follows below intermediate AI progress comments right above active work while streaming (never buried at the top of long turns) and automatically collapses into a compact 1-line Antigravity-style summary (`X/Y steps >`) upon completion or reload, expandable anytime on click.
- **Updated Plugins Icon (`Assets/Icons/grid.svg`, `PluginsView.axaml`):** Replaced `grid.svg` with Hugeicons `dashboard-square-add` (3 rounded squares + `+`) and synced both the Sidebar Plugins nav button and Plugins page header.

### Fixed
- **ACP `"Updated task steps"` Tool Call Interception & Edge Cases (`PlanChecklistHelper`, `AgyAcpClient`, `CopilotAcpClient`, `AgentOrchestrator`, `UiModels`):** Intercepted ACP plan tool calls (`Updated task steps`, `update_steps`, `update_plan`, `todo_write`, `manage_todo_list`, including double-encoded JSON) directly into the live Plan Checklist Card without noisy raw JSON tool rows; ignored metadata-only ACP `plan` updates lacking an `entries`/`steps` array while honoring explicit empty `[]` plan resets; and unified `FinishStreaming` cleanup so interrupted `InProgress` plan steps always persist as `Skipped`/`Failed`.
- **Inline Code Pill Line-Wrap Sliver Artifacts (`MarkdownView`):** Excluded breakable leading/trailing `\u2009` padding characters from `CodePillRanges` (with widened visual pill padding and narrow-rect guarding in `InlinePillBackdrop`) so wrapped inline code pills never leave empty `|` slivers at line ends.
- **Disabled Send Button for Empty Input (`MainWindowViewModel`, `ChatView.axaml`, `AntigravityDarkTheme.axaml`):** Added `CanSendMessage` binding and muted `:disabled` styling on `Button.SendBtn` when both prompt text and attachments are empty.

## [2.1.1] - 2026-12-25
Side-panel file viewer, live plans, colorful icons, sound presets & 115 fixes.

### Added
- **Side Panel File Viewer with Multi-Tab Preview & Code Quoting (`FilePreviewEditorControl`, `LocalFilePreviewHelper`, `MainWindowViewModel.FileViewer`, `MainWindow.axaml`):** Expanded the resizable right Side Panel to 5 tabs (**`Files`** | **`Diff`** | **`Git`** | **`Terminal`** | **`Logs`**) with multi-tab file viewing, path breadcrumbs, async TextMateSharp syntax highlighting, automatic `#L10-L20` line-range highlighting, auto-selection & viewport centering on click, floating **`Quote Ctrl+L`** button/shortcut to cite lines directly into chat, and external IDE fallback.
- **Antigravity-Style Chat File Badges, Clickable `file:///` Links & Inline Code Pills (`FileTypeBadgeHelper`, `MarkdownParser`, `MarkdownView`):** Rendered inline file-type glyph badges (`C#`, `Y`, `>_`, `M↓`, `<>`, `{}`), clickable local `file:///` links opening in the Side Panel File Viewer, and crisp rounded inline code pills drawn behind text via `InlinePillBackdrop` (`TextLayout.HitTestTextRange`) while keeping full drag-selection and `Ctrl+C` copying intact across prose, pills, and links.
- **Live Plan/Task Checklist Card & Dynamic Open-Folder Sidebar Icon (`PlanChecklistHelper`, `WorkspaceTools`, `AgentOrchestrator`, `AgyAcpClient`, `CopilotAcpClient`, `ChatView.axaml`, `folder-open.svg`):** Added live in-chat task progress checklists powered by the built-in `update_plan` tool (BYOK) and ACP `sessionUpdate: "plan"` (Antigravity & Copilot CLI), plus automatic `folder-open.svg` switching when expanding projects in the sidebar.
- **Notification Sound Presets & Volume Control (`NotificationSoundCatalog`, `WavAudioProcessor`, `WindowsNotificationService`, `MainWindow.axaml`):** Added 5 synthesized built-in WAV chimes (`Soft Glass`, `Crystal Ping`, `Warm Marimba`, `Subtle Pop`, `Digital Pulse`) alongside `Built-in Default`, `Windows System Default`, and portable `Custom .wav` (copied to `data/sounds/`), complete with a live `Preview` button and a `0–100%` in-memory PCM volume slider.
- **Live Semantic Colorful Icon Mode (`IconColorModeCatalog`, `AppIconThemeManager`, `SvgIcon`, `MainWindow.axaml`):** Added a restart-free **Icon Color Style** switcher in **Settings → General & Agent** (**`Default (Monochrome)`** vs **`Colorful by Function`** with a live preview strip) that color-codes all 67 functional outline SVG icons for easier visual distinction while preserving official multi-color brand icons, white icons on solid CTA buttons, and dynamic state-encoding colors.

### Changed
- **Zero-Registry Custom Floating Toast & Smooth Animations (`DesktopToastWindow`, `AppAnimationPolicy`, `WindowsNotificationService`):** Replaced OS-level toast dependencies with a pure portable dark floating notification window and centralized `ForceSmoothAnimations` policy handling.

### Fixed
- **Comprehensive 115-Bug Audit Across Core, UI, Providers, ACP, MCP, Git & Security:** Resolved all 113 tracked audit findings (15 Critical, 42 High, 41 Medium, 15 Low) plus 2 post-audit regressions across `KryonDesk.Core` and `KryonDesk.App`, including SSH/SFTP POSIX path containment & `known_hosts` verification, ACP/MCP stdio pooling & Streamable HTTP SSE compliance, provider message merging & safe SSE parsing, Avalonia 12 `SelectableTextBlock` `StyleKeyOverride` text selection, back/forward navigation stack pruning after deleting the active conversation, and `apply-update.ps1` post-launch startup verification with automatic `.bak` rollback before cleanup.
- **CI & Supply-Chain Hardening (`.github/workflows/ci.yml`, `.github/workflows/release.yml`, `scripts/publish.ps1`):** Pinned all external GitHub Actions to 40-character commit SHAs, restricted `ci.yml` permissions to `contents: read`, and added `app.manifest` version synchronization validation to `release.yml`.

## [2.1.0] - 2026-12-24
Live font switching, hybrid auto-titles, Copilot CLI controls & UI polish.

### Added
- **Live Application Font Switcher with 5 Bundled Monospace Fonts (`AppFontCatalog`, `AppFontManager`, `MainWindow.axaml`, `MarkdownView`, `CodeBlockEditorControl`):** Added instant, restart-free font switching in **Settings → General & Agent** with per-option font rendering and a live Regular/Italic ligature preview box across **Ioskeley Mono** *(default)*, **Cascadia Code**, **Fira Code**, **JetBrains Mono**, and **Monaspace Neon Frozen** (full coding ligatures baked in across UI, Markdown, and AvaloniaEdit code blocks), persisted in `data/settings.json`.
- **Hybrid Auto-Generated Conversation Titles (`ConversationTitleService`, `SessionTitleTagFilter`, `CopilotAcpClient`, `AgyAcpClient`, `MainWindowViewModel`, `MainWindow.axaml`):**
  - **Zero-Quota CLI Inline Tag:** Requests a hidden `<session_title>...</session_title>` on the first turn for **Antigravity CLI** and **GitHub Copilot CLI**, streaming-filtered and stripped before display so zero extra CLI requests or quota credits are consumed.
  - **Lightweight BYOK Background Generator:** Summarizes the first exchange in the background (`MaxTokens = 48`, low effort) for OpenAI, Gemini API, Anthropic, OpenRouter, and Custom endpoints.
  - **Smart Fallback, Rename Protection & Settings Toggle:** Strips Indonesian/English conversational filler prefixes, extracts the primary Markdown heading when prompts contain only attachments/images, locks manually renamed sessions (`HasCustomTitle`), and adds an **`Auto-generate conversation titles`** toggle in **Settings → General & Agent**.
- **GitHub Copilot CLI `Install`, `Update` & `Add PATH` Controls (`CopilotCliBinaryService`, `MainWindowViewModel`, `MainWindow.axaml`):** Brought the **GitHub Copilot (PAT)** binary bar in **Settings → Accounts** to full parity with **Antigravity CLI**, adding GitHub Releases version checking, separate `Install` / `Update` / `Add PATH` / `Sync Models` buttons, and synchronized Windows User `PATH` detection.

### Changed
- **Markdown Comment Hiding & Code Block Padding (`MarkdownParser`, `CodeBlockEditorControl`):** Hid HTML comments (`<!-- ... -->`) outside code blocks and inline code to match GitHub Markdown preview behavior, and added container padding (`12, 10, 14, 10`) plus wider line-number gutter and viewport margins inside AvaloniaEdit code blocks so long lines never touch the border.
- **Settings Layout Polish (`MainWindow.axaml`, `AntigravityDarkTheme.axaml`, `UiModels`):** Fixed overflowing text in the **Accounts** isolation banner, reorganized Antigravity and Copilot CLI binary bars into clean 2-row layouts, shortened redundant account status/hint text with ellipsis guards, fixed **API Providers** header wrapping, and widened the **SSH Hosts** Port `NumericUpDown` column (`148px` with explicit field labels and themed styling) so port digits are never obscured by spinner chevrons.

### Fixed
- **ACP Sub-Agent XML Block Leakage (`AcpUpdateGuard`, `AcpSubagentOutputFilter`, `CopilotAcpClient`, `AgyAcpClient`):** Added stateful streaming filtering to strip leaked internal sub-agent XML blocks (`<final_answer>`, `<subagent_result>`, `<subagent_output>`, `<explore_result>`) across chunk boundaries while preserving tag examples inside fenced code blocks, alongside expanded sub-agent metadata markers.
- **Clipped User Chat Bubbles on Paths & Hyphens (`SafeSelectableTextBlock`, `ChatView.axaml`):** Introduced `SafeSelectableTextBlock` with a width safety buffer and ceiling rounding in `MeasureOverride` to prevent Avalonia 12 `Measure`/`Arrange` subpixel mismatches from wrapping and clipping trailing Windows paths (`C:\...`) or hyphenated suffixes (`-nya`) inside user message bubbles.

## [2.0.1] - 2026-12-24
Workspace link guards, clickable chat URLs, OAuth fixes & 5-phase loader.

### Added
- **Clickable External URLs in Chat View (`MarkdownParser`, `MarkdownView`):** Markdown links (`[label](https://...)`) and bare URLs rendered inside chat messages now show a hand cursor and URL tooltip on hover and open directly in the default external browser on click (`http://`, `https://`, and `mailto:` only, blocking unsafe schemes while preserving drag-select text copying).
- **Shared Google Workspace OAuth & Simplified Connector Auth UI (`ConnectorManagerService`, `MainWindowViewModel.Connectors`, `ConnectorViewModels`, `PluginsView.axaml`):** OAuth Client ID and DPAPI-encrypted Client Secret configured on any Google Workspace connector automatically sync across **Gmail**, **Google Drive**, **Google Docs**, and **Google Sheets**, while manual access token inputs move into a collapsed **`Advanced / Manual Token`** panel.

### Changed
- **5-Phase True-Circle Busy AI Loader (`OrbitingDotsLoader`, `ChatView.axaml`):** Replaced the chat busy indicator with a continuous 5-phase animation at `0.80x` tempo (**Orbit Triangle 2× → Wave 2× → Orbiting Comet 2× with wider dot spacing → Breathing 2× → Synchronized Group Flip 1×**) on true circular paths (`rx == ry`).
- **OneDrive Connector Marked `Coming Soon` (`ConnectorManagerService`, `ConnectorViewModels`, `MainWindowViewModel.Connectors`, `PluginsView.axaml`):** Displayed OneDrive in the Marketplace with a non-clickable **`Coming Soon`** status and excluded it from exposed agent tools until seamless sign-in is finalized.

### Fixed
- **ACP Sub-Agent Stream Leakage & Mid-Sentence Thought Splitting (`AcpUpdateGuard`, `CopilotAcpClient`, `AgyAcpClient`, `UiModels`):** Filtered incoming ACP `session/update` notifications by `sessionId` and sub-agent markers so parallel sub-agent text/thought chunks cannot interleave with the main reply, and prevented mid-sentence reasoning chunks from fragmenting active prose into repeated `Thought for 0.1s >` segments.
- **Locked Workspace Context During Active Generation (`ConversationContextGuard`, `ChatView.axaml`, `MainWindowViewModel`):** Disabled Host, Project, and Branch/Worktree selectors (`IsEnabled="{Binding !IsGenerating}"`) and guarded project/host/branch commands while AI generation is active so conversation metadata never diverges from the running turn's workspace.
- **Bounded Streaming Reads for Large Files (`WorkspaceTools`):** Replaced full-file `File.ReadAllLines` loading in `read_file` with bounded `StreamReader` scanning (stopping immediately at `end_line` or the 32,000-character output cap, with an 8 MB scan guard) and added a 10 MB safety limit on `edit_file` and `write_file` diff reads.
- **OAuth2 Loopback Callback Handling (`OAuthPkceHelper`, `OneDriveConnectorProvider`, `GoogleWorkspaceConnectorProviders`):** Updated loopback redirects to `http://localhost:<port>/` for Microsoft and `http://127.0.0.1:<port>/` for Google, and skipped browser `/favicon.ico` requests on the callback listener.

### Security
- **Symlink, Directory Junction & NTFS Hard Link Workspace Containment (`WorkspaceTools`):** Hardened `TryResolveWithinWorkspace` and `EnumerateWorkspaceFiles` to reject symbolic links, NTFS directory junctions (including dangling links), and NTFS hard links pointing outside the canonical workspace root (via Win32 `GetFileInformationByHandle` & `FindFirstFileNameW` fail-closed verification), while still permitting intra-workspace hard links.

## [2.0.0] - 2026-12-24
Connectors Marketplace, Skills, Memory, Terminal, Git Workbench & Diagrams.

### Added
- **Plugins Marketplace & Universal Connectors (`ConnectorModels`, `ConnectorManagerService`, `OAuthLoopbackService`, `ConnectorMcpBridgeServer`, `PluginsView.axaml`):**
  - 7 zero-runtime native Built-in Connectors powered directly by C# REST APIs with official brand SVGs: **GitHub**, **Cloudflare**, **Gmail**, **Google Drive**, **Google Docs**, **Google Sheets**, and **Microsoft OneDrive**, alongside **Custom MCP Servers** (Stdio & HTTP JSON-RPC 2.0).
  - Portable Windows DPAPI (`CurrentUser`) credential storage in `data/connectors.json` with built-in OAuth2 PKCE loopback (`127.0.0.1`) sign-in and manual token support.
  - Granular per-connector permission controls grouped under **`Write / delete`** and **`Read`** accordions with `Allow` / `Ask` / `Off` / automatic **`Custom`** root status. Connector **`Ask`** policies are enforced independently of Composer mode (still requiring confirmation even in **`Turbo`** mode) across all 7 providers, including `agy` and GitHub Copilot CLI via `--mcp-bridge` and a Named Pipe approval gate.
  - `@Connector` mentions in Composer autocomplete (`@GitHub`, `@Cloudflare`, `@Gmail`, `@GoogleDrive`, `@GoogleDocs`, `@GoogleSheets`, `@OneDrive`).
- **Portable Skills & Project Rules (`ProjectContextService`):** Automatically discovers and injects `AGENTS.md`, `.kryonrules`, or `.cursorrules` (with parent-folder `AGENTS.md` fallback) across all 7 providers, plus Markdown skills loaded from `data/skills/*.md` (global portable) and `<workspace>/.kryondesk/skills/*.md` (project-local) invoked via `/<skill-name>` and `/rules`.
- **Context Compaction & Persistent Project Memory (`ProjectContextService`, `MainWindowViewModel`):** Added `/compact [N]` to condense older conversation turns into a structured summary while preserving recent turns and estimating token savings, plus `/remember <note>` and `/memory [clear]` backed by portable `data/memory/<project>.md` files automatically injected into workspace context.
- **Built-in Terminal & Interactive Git Workbench (`InteractiveTerminalService`, `GitService`, `MainWindowViewModel.Workbench`, `MainWindow.axaml`):**
  - Expanded the resizable right Side Panel into 4 tabs: **`Diff`**, **`Git`**, **`Terminal`**, and **`Logs`** (plus `/workbench` and `/terminal` slash commands).
  - **Built-in Terminal:** Auto-detects PowerShell 7 (`pwsh.exe`) with Windows PowerShell fallback, streams stdout/stderr live with automatic `SecretRedactor` masking, supports full process-tree cancellation, and includes one-click **Send to Chat** for instant error diagnosis.
  - **Interactive Git Workbench:** Per-file and bulk Stage/Unstage, quick Diff preview, Stash/Pop, Recent Commits log, Commit box, and **AI Draft** Conventional Commit message generation.
- **Live Mermaid & SVG Diagram Preview (`DiagramSvgRenderer`, `SvgDiagramPreviewControl`, `MarkdownView`):** Zero-WebView native Avalonia vector preview for `mermaid` (`flowchart`/`graph`, `sequenceDiagram`, `pie`) and sanitized `svg` code blocks inside chat with **`Preview` / `Code`** toggle and one-click **`SVG`** copy.

### Changed
- **BYOK-Only Token Usage & Official Account Brand Icons (`ProviderRouter`, `MainWindowViewModel`, `SvgIcon`, `ChatView.axaml`, `MainWindow.axaml`):** Excluded account-quota providers (**Antigravity CLI** and **GitHub Copilot**) from local BYOK token/cost estimates (`Usage` popover and `Settings → Token Usage`) since they track dedicated live quotas, and added official **Google Antigravity** 4-color and **GitHub Copilot** brand SVGs across `Usage`, `Token Usage`, and `Accounts`.
- **Smooth Streaming & UI Polish (`StreamingDeltaBuffer`, `MarkdownView`, `ChatView`, `SvgIcon`, `ConnectorViewModels`):** Velocity-smoothed streaming pacing (`TakeSmoothFrame`), recursive in-place Markdown block reconciliation, 60 FPS smooth scroll, solid `stop.svg` button icon, dark lightbox backdrop polish, multi-layer color/gradient SVG support in `SvgIcon`, and clearer connector auth badges (`Sign in required` / `Token required` instead of `Setup required`).

## [1.1.0] - 2026-12-23
Antigravity CLI (agy), manual multi-account Accounts tab, and /rewind.

### Added
- **Google Antigravity CLI (`agy acp`) Integration (`AgyCliBinaryService`, `AgyAcpClient`, `AgyUsageService`):** Full native ACP runtime support with one-click SHA-512-verified portable binary installation/updating (`data/bin/agy.exe`), optional Windows User PATH registration, `--sandbox` and `--disable-telemetry` runtime flags, TSV `agy models` parsing with cache display-name healing, `ThinkingEffort.Max` level support, grouped live quota rings (`Weekly limit` / `5h limit` across Gemini & Claude/GPT groups), and explicit HTTP 429 quota messaging.
- **Separated `Accounts` & `API Providers` Settings with Strictly Manual Multi-Account Profiles (`AccountModels`, `WorkspaceStore`, `MainWindowViewModel.Accounts`, `MainWindow.axaml`):**
  - Dedicated **Accounts** tab managing CLI/login/PAT integrations (**Antigravity CLI** and **GitHub Copilot**) independently from the **API Providers** tab (OpenAI, OpenRouter, Anthropic, Gemini API, and Custom OpenAI-compatible endpoints).
  - Isolated per-profile Antigravity CLI Google OAuth directories under `data/accounts/agy/<accountId>/.gemini/` (`AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, `AGY_UNIFIED_LOGIN=0`) so multiple profiles and any existing Antigravity App session stay strictly separated.
  - Multi-account GitHub Copilot Fine-Grained PAT profiles encrypted with Windows DPAPI (`CurrentUser`) in `data/accounts.json`, with automatic migration of legacy Copilot PATs from `data/providers.json` and unified `SecretRedactor` registration.
  - Strictly manual account selection via **Settings → Accounts** (`Use` / `Active` badge) with **zero automatic account rotation** on quota limits to respect provider Terms of Service.
- **Model Picker Brand Icons, Orchestrator Submenu & Active Account Footer (`SvgIcon`, `ChatView.axaml`, `ChatView.axaml.cs`):** Added 4-color Gemini and Claude brand SVGs, collapsible **Orchestrator** hover submenu for Antigravity CLI sub-models, unified live quota hover card (`Antigravity CLI` + `GitHub Copilot` + local token usage), and an active account/provider status footer with a quick jump button to `Accounts` or `API Settings`.
- **Universal `/rewind` & `/undo` Conversation and Workspace Rollback (`ConversationRewindHelper`, `MainWindowViewModel.Rewind`, `MainWindow.axaml`, `ChatView.axaml`):** Works across all providers via `/rewind [N]`, `/undo [N]`, the message action bar Rewind button, or double-`Esc` when idle. Displays a checkpoint modal with per-turn impact counts, restores the selected prompt and attachments into the composer for editing, and optionally reverts local workspace files back to their earliest pre-turn state (skipping binary files, enforcing workspace path containment, and safely disabling file rollback in SSH mode).

### Changed
- **Settings Navigation & Slash Commands:** Default Settings entry (`Settings` button and `/settings` slash command) now opens the **Accounts** tab; `/help` and slash autocomplete now include `/rewind` and `/undo`; **Token Usage** now displays both Antigravity CLI and GitHub Copilot live quota cards above local token history.
- **Documentation & Disclaimer:** Updated `README.md` with Antigravity CLI, multi-account portable layout (`data/accounts.json` & `data/accounts/agy/`), `/rewind` & `/undo`, and expanded non-affiliation / manual-only compliance disclaimers.

## [1.0.8] - 2026-12-22
Add Reverse Infinite Scroll and Sliding Window for long chat sessions.

### Added
- **Reverse Infinite Scroll & Scroll Anchoring (`ChatMessageWindowHelper`, `MainWindowViewModel`, `ChatView`):** Long conversations now render the latest 30 messages on open and incrementally prepend 20 earlier messages on upward scroll (or via the top `Load earlier messages (N more)` header pill with `OrbitingDotsLoader`), preserving exact reading position via extent-delta scroll anchoring while keeping full `SessionDiffFiles` available in the Side Panel.
- **Active Sliding Window & Thumbnail Disposal (`UiModels`, `MainWindowViewModel`, `ChatView`):** Automatically trims the oldest UI message items back to 30 when active messages exceed 45 while pinned to the bottom (or upon sending a new prompt / clicking Scroll to Bottom) without deleting conversation history, and disposes `AttachmentViewModel` image thumbnails on trim/clear.

## [1.0.7] - 2026-12-22
Fix chat auto-scroll jumps and composer Project/SSH/Branch flyout selection.

### Fixed
- **Stable Sticky Auto-Scroll in Chat (`ChatView.axaml`, `ChatView.axaml.cs`, `ChatScrollVisibilityHelper`):** Replaced `VirtualizingStackPanel` in the chat message list with `StackPanel` to eliminate estimated-height re-anchoring jumps during AI streaming and reply completion, tracked explicit user scroll gestures (`PointerWheelChanged`, scrollbar drag, navigation keys) so layout reflows never falsely unpin auto-scroll, suppressed child `RequestBringIntoViewEvent` bubbling while pinned, added a post-layout pin pass, and preserved bottom alignment on cancelled/errored turns.
- **Composer Project, SSH Host & Git Branch Flyout Selection (`ChatView.axaml`, `ChatView.axaml.cs`):** Read bound `Tag` / `DataContext` values before calling `Flyout.Hide()` so Avalonia does not clear the binding before executing the selection command, and wrapped the Project, Git Branch, and SSH Host flyout lists in bounded `ScrollViewer` containers with ellipsis trimming.

## [1.0.6] - 2026-12-22
Fail-closed tool approval for automations.

### Security
- **Fail-Closed Tool Approval:** `AgentOrchestrator` and `CopilotAcpClient` now deny tools that require approval when no `OnApprovalRequested` callback is available (e.g. background automations with `RequestReview`), instead of executing them automatically.

## [1.0.5] - 2026-12-22
Clean activity paths, ACP locations & virtualization highlight recovery.

### Changed
- **ACP `locations` Parsing & Orchestrator Normalization:** Added `CopilotAcpClient.ParseToolCallLocation` and propagated normalized `TargetPath` and line numbers across both ACP and built-in `AgentOrchestrator` steps.

### Fixed
- **Clean Activity File Paths & Ellipsis Guard:** Upgraded `AgentActivityFormatter` with Windows/URI path normalization (`/C:/...`, `file://`, trailing `#L1-50` line ranges), `IsTruncatedEllipsisToken` / `ExtractSafeFileName`, embedded full-path replacement, and `AgentStepViewModel` safe filename extraction so live headers and step rows never display raw full paths or truncated `...` tokens.
- **Virtualization Highlight Recovery & Idle Loader Guard:** `MarkdownView` now recovers syntax highlighting on `OnAttachedToVisualTree` after `VirtualizingStackPanel` detach/reattach and guards `Clipboard.SetTextAsync`, while `OrbitingDotsLoader` watches ancestor visibility (`IsEffectivelyVisible`) and binds directly in `ChatView.axaml` to stop hidden timers.

## [1.0.4] - 2026-12-21
Smooth 60 FPS streaming, AvaloniaEdit code blocks & virtualization.

### Added
- **`Avalonia.AvaloniaEdit 12.0.0` Code Block Viewer (`CodeBlockEditorControl`):** Read-only OLED dark code blocks (`#0d0d10`, `IoskeleyMono`, line numbers, smart `640px` height cap for `>42` lines) with `O(1)` incremental `Document.Insert` appends during streaming and viewport-virtualized syntax coloring driven by background `TextMateSharp 3.0.2`.
- **60 FPS Adaptive Smooth Stream Pacer (`StreamingDeltaBuffer.TakeAdaptiveFrame`):** Thread-safe delta coalescing and frame-paced draining (`16ms` render-aligned timer) with UTF-16 surrogate pair safety to eliminate choppy stop-and-go token pauses while catching up instantly on large bursts and turn barriers.
- **`VirtualizingStackPanel` Virtualization:** Enabled true viewport virtualization (with internal `ScrollViewer` templates) for Chat Messages (`ChatView`), Review Diff lines (`SelectedDiffLines`), and Live Logs (`LiveLogs`).

### Changed
- **Incremental In-Place Markdown Updates:** `MarkdownView` now diffs root blocks structurally (`BlocksEqual`) and updates growing code blocks, paragraphs, and headings in-place instead of clearing `_root.Children`, preserving layout stability and horizontal scroll positions during streaming.
- **Non-Blocking Syntax Highlighting & Caching:** `CodeSyntaxHighlighter` caches loaded `IGrammar` instances, frozen `ImmutableSolidColorBrush` instances, and bounded LRU highlight results (`128` entries under a separate `CacheLock`), enforces a `35ms` per-line timeout and `4,000`-char minified-line guard, and runs highlighting asynchronously off the UI thread for both Markdown code blocks and `Review Diff` context lines.

### Fixed
- **Eliminated UI Thread Freeze on Heavy Code Blocks:** Streaming long PHP/HTML/TypeScript code blocks no longer freezes or triggers Windows "Not Responding".
- **Eliminated Streaming Scroll Jitter & Spurious Scroll-Up Button:** Synchronized sticky auto-scroll in `ChatView` (`DispatcherPriority.Render` and immediate layout-cycle offset sync, removed duplicate `ScrollToEnd()`) and filtered delayed programmatic scroll-down notifications so the floating `↑` button only appears on manual scrolling.

## [1.0.3] - 2026-12-21
7 core libraries, 3-level Projects tree, slim scrollbars & timeline polish.

### Added
- **Syntax Highlighting (`TextMateSharp 3.0.2`):** Full dark-themed syntax coloring (60+ languages/extensions) for fenced code blocks in Markdown replies and unchanged context lines in the `Review Diff` side panel.
- **Fast Myers Diff & Word-Level Highlighting (`DiffPlex 1.9.0`):** Upgraded `UnifiedDiffBuilder` to `DiffPlex` for accurate large-file diffs with inline word-level emphasis inside added/removed lines.
- **Resilient HTTP Auto-Retry (`Polly.Core 8.9.1`):** Global `ResilientHttpHandler` with exponential backoff + jitter and `Retry-After` support for transient `HTTP 408/429/500/502/503/504` errors across all HTTP providers, MCP HTTP, updater, and Copilot Quota.
- **Accurate Token Counting (`Microsoft.ML.Tokenizers 3.0.0`):** `o200k_base` tokenizer for the Context Ring covering messages, reasoning, attachment previews, pending prompt text, and image token estimates.
- **Cron Scheduling (`Cronos 0.13.0`):** Optional standard 5-field cron expressions (e.g. `0 9 * * 1-5`) in Automations with validation while retaining interval-minute compatibility.
- **Persistent SSH & Native SFTP (`SSH.NET 2026.0.1`):** Pooled `SshClient`/`SftpClient` sessions for faster remote `run_command`, `read_file`, `write_file`, `edit_file`, and `list_directory` across all providers with `ssh.exe` fallback for commands.
- **Instant Full-Text Search (`Microsoft.Data.Sqlite 10.0.16` FTS5):** Portable `data/search-index.db` automatically synced with `data/conversations/*.json` for fast `Ctrl+K` BM25 search with punctuation-safe query sanitization.
- **3-Level Sidebar `Projects` Tree:** Organized projects under collapsible `This Computer` and `Clouds/SSH` categories (all collapsed by default), with automatic syncing when adding/removing SSH hosts.

### Changed
- **Antigravity-Style Timeline & Markdown Polish:** Added colored file-type badges (`C#`, `TS`, `JS`, `PY`, `GO`, `RS`, etc.) and clean filenames on read/edit steps, humanized `>= 60s` durations (e.g. `4m 5s`), concise shell/git command summaries, minimalist borderless `Thought process` toggles, softer inline code pills, and refined paragraph/code spacing.
- **Slim 6px Dark Scrollbars:** Replaced FluentTheme's bulky hover-expanding arrow scrollbars with fixed 6px rounded pill scrollbars placed beneath code blocks and GFM tables (`AllowAutoHide = false`) so text is never obscured.

### Fixed
- **Updater `.bak` Auto-Cleanup:** `apply-update.ps1` now deletes `KryonDesk.exe.bak` and itself after restarting the new executable, and startup runs `CleanupLeftoverBackups(...)` to remove any leftover `.bak` or stale staging artifacts.
- **SSH Safe Overwrite Guard:** `SshSessionPool.TryReadFileAsync` distinguishes missing files (`Exists = false`) from permission/network errors, aborting remote `write_file` immediately on read failure instead of overwriting existing files.
- **Strict SSH Workspace Isolation:** SSH mode never silently falls back to local disk tools (`read_file`, `write_file`, `edit_file`, `list_directory`, `search_files`, `git_status`, `git_diff`) when SFTP fails or no host is configured.
- **Trailing Newline Diff Count:** `UnifiedDiffBuilder` strips a single terminal newline before splitting logical lines so new/deleted files no longer report a phantom extra blank line.

## [1.0.2] - 2026-12-21
Image paste/vision, sticky auto-scroll, collapsible diff card & version fix.

### Added
- **Clipboard Screenshot Paste & Multimodal Vision:** Paste screenshots (`Ctrl+V` / `Shift+Insert`), drag-and-drop images, or pick images via `+ Add Context -> Images` with portable `data/attachments/` storage, composer/chat thumbnails, full-screen dark lightbox preview, automatic BMP-to-PNG conversion, and multimodal payloads for OpenAI, OpenRouter, Anthropic, Gemini, GitHub Copilot CLI ACP, and custom OpenAI-compatible APIs.
- **Collapsible File Changes Card & Universal Turn Diff Tracking:** Added an Antigravity-style collapsible `N files changed +N -M` summary card (collapsed by default, without a `Review` button) listing per-file badges/icons, paths, and line stats across all providers including GitHub Copilot CLI via `WorkspaceDiffTracker`; clicking any file opens its unified diff in the Side Panel.
- **Resizable Right Side Panel:** Added a draggable resize handle (`300..780px`, persisted in `settings.json`, double-click to reset to `420px`) with distinct active styling for `Review Diff` and `Live Logs` tabs.

### Changed
- Renamed the right titlebar side-panel button tooltip from `Live Logs panel` to `Toggle Side Panel`, toggling open/closed while preserving the active tab.

### Fixed
- **Sticky Chat Auto-Scroll:** Chat now automatically scrolls to the newest message on send, conversation open, and live AI streaming while respecting manual upward scrolling without flashing floating scroll buttons.
- **Dynamic Assembly Version Detection:** Replaced the hardcoded `"1.0.0"` constant in `GitHubUpdateService.CurrentVersion` (and ACP/MCP `clientInfo`) with automatic assembly version resolution so About and the GitHub Releases updater always match the built `.csproj` version.
- **README Status Badges:** Switched `badges.botsec.dev` URLs to the Shields.io route format (`/badge/<label>-<message>-<color>` and `/github/...`) to resolve `404 badge not found`.

## [1.0.1] - 2026-12-21
Markdig GFM Markdown engine, turn/process hardening, and startup UI polish.

### Changed
- **Markdig CommonMark & GFM Engine:** Upgraded Markdown parsing and rendering to **Markdig 1.8.0** with native Avalonia rendering supporting nested emphasis/code/strikethrough, glob-safe literal handling, full GFM tables with horizontal scrolling, nested/task lists with preserved numbering, multi-backtick/tilde code fences, and soft/hard line breaks.
- **Cleaner Startup Sidebar:** **Projects** (including all project folders) and **Conversations** now start collapsed by default on startup.
- **Seamless Thinking Indicator:** Replaced the bordered `Thinking...` initial placeholder bubble with a flat, borderless inline status row matching live activity segments.

### Fixed
- **Turn Isolation & CTS Lifecycle:** Scoped active generation state to the target conversation/provider/model so cancelled or late-finishing turns cannot leak into newly opened chats, and disposed per-turn `CancellationTokenSource` instances safely.
- **Subprocess Deadlock & Orphan Cleanup:** Updated `run_command` and Git subprocess execution to read stdout/stderr concurrently with a 30-second linked timeout and terminate the entire process tree on cancellation or exit.

### Security
- Applied automatic `SecretRedactor` redaction to `git_status` and `git_diff` tool output.

## [1.0.0] - 2026-12-21
Initial portable release with multi-API AI workspace and Antigravity Dark UI.

### Added
- **Antigravity Dark (OLED) Desktop Shell:** Native `.NET 10` + `Avalonia UI 12.2.1` + `CommunityToolkit.Mvvm` interface with embedded `IoskeleyMono` typography, custom geometric `K` icon, Hugeicons SVGs, frameless titlebar, and in-app toast/modal dialogs.
- **Multi-Provider Native Streaming:** Adapters for OpenAI, OpenRouter, Anthropic (native Messages API), Gemini (native `streamGenerateContent`), **GitHub Copilot CLI Portable (ACP via Fine-Grained PAT)**, and custom OpenAI-compatible endpoints.
- **GitHub Copilot CLI Portable & Live Quota:** Downloads and manages `data/bin/copilot.exe` with `SHA256SUMS.txt` verification, defaults to **Auto** mode (compatible with Copilot Free), and detects active plan/quota (`Copilot Free`, `Pro`, `Pro+`, `Business`, `Enterprise`) via Fine-Grained PAT.
- **Floating Composer & Model Picker:** Host (`This computer` / SSH), Project selector, Git branch & worktree creator, `+ Add Context`, searchable collapsed-by-default Provider/Model tree with automatic `Thinking effort` hover submenu and live `View Usage` card, `Agent` / `Chat-only` mode selector, Local Permissions (`Request Review`, `Auto`, `Turbo`), `Enter` to send, `Shift+Enter` auto-list continuation, and context usage ring.
- **Interleaved Agentic Timeline:** Chronological message segments separating assistant commentary from collapsible `Worked for ...` blocks (collapsed by default with dynamic chevrons), smooth Gemini-style `OrbitingDotsLoader`, live action labels (`Finding`, `Viewing`, `Searching`, `Editing`, `Checking`, `Running`), human-readable step detail cards with live tool outputs, inline tool approval cards, and unified Diff Review drawer.
- **Sidebar & Productivity UX:** Resizable auto-fit sidebar, collapsible & pinnable **Projects** and **Conversations** roots, right-click **Rename Conversation** modal, quick search (`Ctrl+K`), smart smooth Scroll Up/Down buttons, **Open IDE** targeting **Zed IDE**, instant provider `On/Off` switches, MCP plugin manager (Stdio & HTTP JSON-RPC 2.0), Automations scheduler, and native Windows toast notifications with custom sound.
- **Portable Architecture & Updater:** Single-file self-contained `win-x64` executable storing all state in `data/` next to the binary, zero Registry / zero `%AppData%`, `asInvoker` manifest, single-instance named Mutex guard, window state persistence, `ForceSmoothAnimations` override, and GitHub Releases updater with atomic restart.

### Security
- Windows DPAPI (`CurrentUser`) encryption for stored API keys and GitHub PATs with automatic secret redaction in live logs and daily log files.
- Strict workspace root containment (`TryResolveWithinWorkspace`) blocking path traversal (`..`), out-of-workspace absolute paths, and sibling prefix escapes across built-in file and diff tools.
- Mandatory SHA-256 verification before staging or applying updates (releases missing `KryonDesk.exe.sha256` are rejected).
- Safe SSH remote execution using `ProcessStartInfo.ArgumentList` and POSIX single-quote path escaping.
- 1-second regex match timeout in `search_files` to prevent catastrophic backtracking stalls.
- Asynchronous stderr draining for stdio MCP servers to prevent pipe deadlocks, plus quoted argument tokenization and environment variable forwarding for Copilot ACP MCP plugins.
