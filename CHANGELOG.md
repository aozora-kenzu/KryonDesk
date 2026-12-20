# Changelog

All notable changes to **KryonDesk** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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
