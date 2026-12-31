<p align="center">
  <img src="src/KryonDesk.App/Assets/appicon.png" width="96" alt="KryonDesk Icon" />
</p>

<h1 align="center">KryonDesk v2 (v2.2.0)</h1>

<p align="center">
  Portable Windows desktop multi-provider AI agentic workspace built with .NET 10, Avalonia UI 12, and CommunityToolkit.Mvvm.
</p>

<p align="center">
  <a href="https://github.com/aozora-kenzu/KryonDesk/actions/workflows/ci.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/KryonDesk/ci.yml?logo=githubactions&amp;logoColor=white" alt="CI" /></a>
  <a href="https://github.com/aozora-kenzu/KryonDesk/actions/workflows/release.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/KryonDesk/release.yml?logo=githubactions&amp;label=release&amp;logoColor=white" alt="Release build" /></a>
  <a href="https://github.com/aozora-kenzu/KryonDesk/releases"><img src="https://badges.botsec.dev/github/v/release/aozora-kenzu/KryonDesk?logo=github&amp;logoColor=white" alt="Release" /></a>
  <a href="https://github.com/aozora-kenzu/KryonDesk/commits/main"><img src="https://badges.botsec.dev/github/last-commit/aozora-kenzu/KryonDesk?logo=github&amp;logoColor=white" alt="Last commit" /></a>
</p>
<p align="center">
  <a href="LICENSE"><img src="https://badges.botsec.dev/github/license/aozora-kenzu/KryonDesk?logo=github&amp;logoColor=white" alt="License" /></a>
  <a href="https://github.com/aozora-kenzu/KryonDesk/releases"><img src="https://badges.botsec.dev/github/downloads/aozora-kenzu/KryonDesk/total?logo=github&amp;logoColor=white" alt="Total downloads" /></a>
  <img src="https://badges.botsec.dev/badge/Windows-10%2F11-0078D4" alt="Windows 10/11" />
  <img src="https://badges.botsec.dev/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 10" />
  <img src="https://badges.botsec.dev/badge/Avalonia-12.2-3fb950?logo=avaloniaui&amp;logoColor=white" alt="Avalonia 12.2" />
</p>
<p align="center">
  <a href="https://bestmcp.it/autonomous-agents/kryondesk/?utm_source=github&amp;utm_medium=readme_badge&amp;utm_campaign=badge"><img src="https://bestmcp.it/badge/github/aozora-kenzu/KryonDesk.svg" alt="Listed on Best MCP" /></a>
  <a href="https://m8ven.ai/mcp/aozora-kenzu/kryondesk?s=readme"><img src="https://m8ven.ai/badge/mcp/aozora-kenzu/kryondesk" alt="M8ven Score" /></a>
</p>
<p align="center">
  <a href="https://t.me/AozoraKZ"><img src="https://badges.botsec.dev/badge/Telegram-2CA5E0?logo=telegram&amp;logoColor=white" alt="Telegram" /></a>
  <a href="mailto:aozora@botsec.dev"><img src="https://badges.botsec.dev/badge/Email-D14836?logo=gmail&amp;logoColor=white" alt="Email" /></a>
  <a href="https://akzhub.dev"><img src="https://badges.botsec.dev/badge/Website-58a6ff?logo=googlechrome&amp;logoColor=white" alt="Website" /></a>
  <a href="https://sociabuzz.com/akz_team/tribe"><img src="https://badges.botsec.dev/badge/Donate-SociaBuzz-7ACA41?logo=githubsponsors&amp;logoColor=white" alt="Donate on SociaBuzz" /></a>
</p>

<p align="center">
  <img src="docs/screenshots/hero-workspace.png" width="100%" alt="KryonDesk Active Agentic Workspace" />
</p>

## Overview

**KryonDesk** is a 100% portable single-file Windows desktop workspace that unifies CLI account providers (**Google Antigravity CLI `agy`** & **GitHub Copilot CLI**), pure API-key providers, and **Universal Connectors** (7 native REST integrations + Custom MCP) under an **Antigravity Dark (OLED)** interface using live-switchable embedded monospace typography (**Ioskeley Mono**, **Cascadia Code**, **Fira Code**, **JetBrains Mono**, and **Monaspace Neon Frozen**) and Hugeicons SVGs. It runs with zero Windows Registry writes, zero `%AppData%` pollution, and zero administrator elevation (`asInvoker`).

> [!IMPORTANT]
> **Unofficial Client Disclaimer:** **KryonDesk** is an independent, unofficial third-party desktop application developed by Aozora Kenzu / AKZ Team. It is **not affiliated with, endorsed, sponsored, or officially supported by** Google, Google Antigravity (`agy`), Google Workspace, GitHub, Microsoft, Cloudflare, OpenAI, Anthropic, OpenRouter, or any other integrated service providers. Account switching is strictly manual—KryonDesk never auto-rotates accounts on quota limits. All trademarks belong to their respective owners.

## Screenshots

| Home & Empty State | Multi-Provider Model Tree |
| :---: | :---: |
| ![Home & Empty State](docs/screenshots/home-empty.png) | ![Multi-Provider Model Tree](docs/screenshots/model-picker.png) |
| **Appearance & Live Chat Themes** | **Providers & API Configuration** |
| ![Appearance & Live Chat Themes](docs/screenshots/settings-appearance.png) | ![Providers & API Configuration](docs/screenshots/settings-providers.png) |
| **About & Portable Updater** | |
| ![About & Portable Updater](docs/screenshots/about-updater.png) | |

## Highlights

- **Plugins Marketplace & Universal Connectors (Zero-Runtime + Custom MCP):** Built-in native REST connectors with official brand SVGs (**GitHub**, **Cloudflare**, **Gmail**, **Google Drive**, **Google Docs**, **Google Sheets**, and **Microsoft OneDrive** *(Coming Soon)*) plus **Custom MCP Servers** (Stdio & HTTP JSON-RPC 2.0), DPAPI-encrypted credentials in `data/connectors.json`, built-in OAuth2 PKCE loopback sign-in with shared Google Workspace credentials, `@Connector` mentions, and granular **`Write / delete`** & **`Read`** permission accordions (`Allow` / `Ask` / `Off` / `Custom`) enforced across all 7 providers (including `agy` & GitHub Copilot CLI via `--mcp-bridge` Named Pipe approval gate) independently of Composer `Turbo` mode.
- **Unified Accounts & API Providers Architecture:** Dedicated **Settings → Accounts** tab for **Google Antigravity CLI (`agy acp`)** (portable SHA-512-verified `data/bin/agy.exe` + one-click `Install`/`Update`/`Add PATH` + isolated multi-account Google profiles in `data/accounts/agy/<id>/.gemini/` + live grouped quota rings with official Antigravity icon) and **GitHub Copilot CLI Portable (`copilot.exe`)** (SHA-256-verified `Install`/`Update`/`Add PATH` + multi-account DPAPI-encrypted Fine-Grained PATs + Auto mode + live quota % with official Copilot icon), cleanly separated from **Settings → API Providers** (OpenAI, OpenRouter, Anthropic Messages API, Google Gemini API, and unlimited custom OpenAI-compatible endpoints) and BYOK-only token/cost tracking. Account switching is **100% manual** with zero automatic rotation on quota limits.
- **Live Font, Chat Size, Appearance Themes, Custom Presets & True Monochrome/Colorful Icons:** Dedicated **Settings → Appearance** tab bundling 5 monospace coding fonts (**Ioskeley Mono**, **Cascadia Code**, **Fira Code**, **JetBrains Mono**, and **Monaspace Neon Frozen**), a **Chat View Font Size** slider (`10–22 px`), **8 built-in Chat View color presets** (including **Cloudflare Dark** & **Cloudflare Dark v2**), Bold text weight (`Medium`–`ExtraBold`) & color controls, 11 per-element hex/swatch pickers, named user-saved **Custom Presets**, a **Live Chat View Preview**, and accurate **Icon Color Style** (**`Default (Monochrome)`** truly neutralizes non-brand/non-status icons; **`Colorful by Function`** applies full semantic colors); plus **20 built-in WAV chimes** / `Custom .wav` notifications and hybrid auto-titles.
- **Hybrid File Editor, Image Overview, Side Panel File Viewer, Built-in Terminal, Git Workbench & Live Diagram Preview:** Resizable 5-tab right Side Panel (**`Files`** | **`Diff`** | **`Git`** | **`Terminal`** | **`Logs`**) featuring a multi-tab **File Viewer** with inline **`Edit`/`Save` (`Ctrl+S`)/`Revert`**, dedicated full **`Editor`** view with dirty-tab close guard, interactive **Image Overview** (`PNG`, `JPEG`, `WEBP`, `GIF`, `BMP`, `ICO` with Fit/Zoom `−`/`+`/`1:1` & Lightbox), path breadcrumbs, async TextMateSharp highlighting, automatic `#L10-L20` line-range highlighting/selection/centering, and floating **`Quote Ctrl+L`** to cite code into chat; live PowerShell streaming (`pwsh.exe` / `powershell.exe`) with `SecretRedactor` masking, nested server process-tree **Stop** (`taskkill /T /F` + Win32 Job Object), and **Send to Chat**; interactive Git staging/unstaging, diff preview, Stash/Pop, recent commits, and **AI Draft** Conventional Commit generation; plus zero-WebView native Avalonia **`Preview` / `Code`** vector rendering for `mermaid` (`flowchart`, `sequenceDiagram`, `pie`) and sanitized `svg` blocks directly inside chat.
- **Antigravity-Style Chat Rendering, Auto-Follow Plan Card, Turn Dots & Compact Floating Composer:** Inline file-type glyph badges (`C#`, `Y`, `>_`, `M↓`, `<>`, `{}`), clickable local `file:///` links opening in the Side Panel File Viewer, hover-only external URL underlines, rounded inline code pills with full drag-select/`Ctrl+C` support, auto-follow & auto-collapse Task Steps checklist card (`X/Y steps >`, 2×2 sliding blocks animation, `update_steps`/`update_plan` & ACP `plan`), left-edge **Chat Turn Navigation Dots & Grouped Pills** with interactive hover menus, keyboard access & click-to-jump, and a compact floating composer whose top context pills (`This computer` / Project / Branch) show cleanly on empty chat state—complete with Git branch & isolated worktree creator, `+ Add Context`, clipboard screenshot paste (`Ctrl+V`), searchable collapsible Model Tree, **Orchestrator** hover submenu, automatic `Thinking effort` (`Low` → `Max`), reliable file-restoring `/rewind` & `/undo` (or double-`Esc`), velocity-smoothed 60 FPS streaming pacer, **Reverse Infinite Scroll + Sliding Window**, and accurate **Tiktoken (`o200k_base`)** context ring.
- **Hardened Security, Resilience & Portability:** API keys, Copilot PATs, Connector secrets, and Automation webhooks/Telegram tokens encrypted with Windows DPAPI (`CurrentUser`), isolated per-account Antigravity OAuth sessions, automatic secret redaction in live/file/terminal logs, idempotency-aware **Polly** HTTP auto-retry (safe `GET`/`HEAD`/`OPTIONS` retries + explicit pre-execution `408`/`429`/`503` opt-in for AI APIs + `Retry-After`), persistent **SSH.NET** SFTP/SSH sessions with `known_hosts` verification and strict POSIX path containment, strict workspace containment blocking symlinks, NTFS directory junctions, and escaping NTFS hard links, bounded streaming file reads, fail-closed shell command allowlist & tool approval (including ACP argument decoding and background automations), **Encrypted Portable Backup & Restore (`.kryonbackup`, AES-256-GCM + PBKDF2-SHA256)** with cross-PC DPAPI secret re-encryption, Zero-Registry custom dark floating toasts, single-instance named Mutex guard, `ForceSmoothAnimations` override, and GitHub Releases auto-updater with `.sha256` verification, post-launch startup checks, and automatic `.bak` rollback/cleanup.
- **Multi-Agent Swarm, Remote SFTP Browser, Export, Multi-Currency & Automation Webhooks:** Run up to 6 concurrent AI workers in isolated Git worktrees (**`Swarm`** view & `/swarm`), browse & preview remote SSH/SFTP and local workspace files inside the **`Files`** side panel, export conversations to Markdown or standalone OLED HTML (`/export`), track per-project BYOK costs and monthly budget alerts across **14 currencies** (including **`IDR` / Rupiah** with live rate refresh), and send **Automation** run results to **Telegram**, **Discord**, or custom **HTTPS Webhooks** with persisted execution history.

## Supported Capabilities

- OpenAI & OpenAI-compatible SSE streaming (`/chat/completions` + tool calls + usage)
- OpenRouter catalog & model sync with metadata-driven reasoning level detection
- Anthropic native SSE (`/v1/messages` + `thinking_delta` + `tool_use`)
- Gemini native SSE (`streamGenerateContent?alt=sse` + thought parts + `functionCall`)
- **Google Antigravity CLI (`agy acp`)** portable runtime (`data/bin/agy.exe`) with SHA-512 verification, optional `--sandbox` / `--disable-telemetry` flags, Windows User PATH helper, isolated multi-account Google OAuth profiles (`data/accounts/agy/<accountId>/.gemini/`), **Orchestrator** sub-model menu, `thought_level` (`Low` → `Max`), and live grouped quotas (`Weekly limit` / `5h limit`)
- **GitHub Copilot CLI** portable ACP runtime (`data/bin/copilot.exe`) with SHA-256 verification, `Install` / `Update` / `Add PATH` controls, multi-account Fine-Grained PATs (DPAPI-encrypted), **Auto** mode (Copilot Free compatible), and automatic plan/quota detection (`Copilot Free`, `Pro`, `Pro+`, `Business`, `Enterprise`)
- **Built-in Native Connectors** (**GitHub**, **Cloudflare**, **Gmail**, **Google Drive**, **Google Docs**, **Google Sheets**, and **Microsoft OneDrive** *(Coming Soon)*) + **Custom MCP Servers** (Stdio with async stderr draining + HTTP JSON-RPC 2.0) with DPAPI secret storage, OAuth2 PKCE loopback (with shared Google Workspace credentials), and per-action `Allow` / `Ask` / `Off` policies enforced across all 7 providers via `--mcp-bridge`
- Local or SSH built-in tools (`read_file`, `write_file`, `edit_file`, `list_directory`, `search_files`, `run_command`, `git_status`, `git_diff`) constrained to the active workspace root (blocking symlinks, directory junctions, and escaping NTFS hard links)
- `@` workspace file & active `@Connector` mentions, `/` slash commands (`/compact`, `/remember`, `/memory`, `/rules`, `/workbench`, `/terminal`, `/swarm`, `/export`, `/rewind`, `/undo`, `/clear`, `/diff`, `/git`, `/usage`, `/settings`, `/review`, `/help`, plus `/<portable-skill>`), and double-`Esc` rewind picker
- **Portable Skills, Project Rules, Context Compaction & Persistent Memory:** Auto-injects workspace rules (`AGENTS.md`, `.kryonrules`, `.cursorrules`, with parent `AGENTS.md` fallback) and persistent project memory (`data/memory/<project>.md` via `/remember` & `/memory`) across all 7 providers, supports reusable Markdown skills (`data/skills/*.md` & `.kryondesk/skills/*.md` via `/<skill>` & `/rules`), and compacts long threads with `/compact [N]`.
- Native CommonMark & GFM Markdown rendering powered by **Markdig** with recursive in-place streaming updates, responsive fit-and-wrap Markdown tables (falling back to non-overlay horizontal scroll + `Shift+Wheel` for extra-wide tables), GitHub-style HTML comment hiding outside code blocks, inline file-type glyph badges, clickable local `file:///` links (opening in the Side Panel File Viewer), clickable external web links (`http`/`https`/`mailto`), rounded inline code pills with full text selection, live plan/task checklists (`update_plan` & ACP `plan`), **`AvaloniaEdit 12`** read-only code blocks (line numbers, padded gutter/viewport, non-overlay horizontal scrollbars, per-block `Wrap` toggle, `O(1)` incremental streaming append, smart `640px` height cap), background **TextMateSharp** syntax highlighting (60+ languages), live-switchable monospace fonts (including **Monaspace Neon Frozen** ligatures), and **Live Mermaid & SVG Vector Preview** (`Preview` / `Code` toggle + SVG copy)
- Multimodal vision & screenshot paste (`Ctrl+V` / `Shift+Insert`, drag-and-drop, PNG/JPG/WebP/GIF/BMP with auto BMP-to-PNG conversion) stored portably in `data/attachments/` and sent via OpenAI `image_url`, Anthropic `image`, Gemini `inlineData`, Antigravity ACP `image`, and Copilot ACP `image` content blocks
- 5-tab resizable Side Panel (**`Files`** | **`Diff`** | **`Git`** | **`Terminal`** | **`Logs`**): multi-tab **File Viewer** with `#L10-L20` auto-selection & **`Quote Ctrl+L`**, turn-scoped **DiffPlex** word-level diffs & multi-turn `/rewind` rollback, **Interactive Git Workbench** (stage/unstage, diff preview, stash/pop, commit + AI Draft, recent commits), and **Built-in PowerShell Terminal** with live streaming and **Send to Chat**
- **Polly** idempotency-aware HTTP auto-retry with `Retry-After` handling, **Microsoft.ML.Tokenizers** (`o200k_base`) token counting, **Cronos** 5-field cron scheduling, persistent **SSH.NET** SFTP/SSH sessions, and **SQLite FTS5** instant conversation search (`data/search-index.db`)

## Portable Setup & Directory Layout

Download `KryonDesk.exe` (or extract `KryonDesk-v2.2.0-win-x64-portable.zip`) into any writable folder and run it directly:

```text
KryonDesk/
|-- KryonDesk.exe
`-- data/
    |-- settings.json
    |-- accounts.json        (multi-account Antigravity CLI profiles & DPAPI-encrypted Copilot PATs)
    |-- providers.json       (DPAPI-encrypted API provider keys & cached model catalogs)
    |-- connectors.json      (DPAPI-encrypted Built-in Connector tokens/OAuth credentials & policies)
    |-- projects.json
    |-- ssh-hosts.json
    |-- automations.json
    |-- plugins.json         (Custom MCP server definitions & per-tool permission policies)
    |-- usage.json           (BYOK token & cost tracking)
    |-- window-state.json
    |-- search-index.db      (SQLite FTS5 full-text search index)
    |-- accounts/
    |   `-- agy/<id>/.gemini/ (isolated per-account Antigravity CLI OAuth token storage)
    |-- attachments/         (portable pasted screenshots & attached images)
    |-- backups/             (automatic pre-restore safety snapshots)
    |-- bin/                 (optional portable agy.exe & copilot.exe binaries)
    |-- copilot-home/        (isolated portable Copilot CLI home)
    |-- conversations/
    |-- logs/
    |-- memory/              (persistent per-project Markdown memory files via /remember)
    |-- skills/              (global portable Markdown skills invoked via /<skill-name>)
    |-- sounds/              (optional custom portable notification .wav files)
    `-- updates/
```

> [!NOTE]
> **Single-file native library extraction:** Because `KryonDesk.exe` is published as a self-contained .NET single-file binary with `IncludeNativeLibrariesForSelfExtract=true`, the .NET runtime extracts bundled native libraries (such as `e_sqlite3.dll` and `libSkiaSharp.dll`) to `%TEMP%\.net\` by default. All application config, state, logs, and secrets remain inside `<ExeDir>\data\`. To keep extracted runtime binaries portable alongside the executable as well, set the environment variable `DOTNET_BUNDLE_EXTRACT_BASE_DIR=<ExeDir>\data\runtime` before launching `KryonDesk.exe`.

## Build, Test & Publish from Source

Requirements: **.NET 10 SDK** on Windows (`win-x64`).

```bat
build.bat --no-pause
```

This runs all xUnit tests and outputs:
- `dist\win-x64\KryonDesk.exe`
- `dist\win-x64\KryonDesk.exe.sha256`

## Solution Architecture

```text
KryonDesk/
|-- src/
|   |-- KryonDesk.Core/       (Connectors & MCP Bridge, Agy ACP/CLI/Usage, Copilot ACP/Quota, Providers, Agent/Skills/Memory/Terminal/Rewind, Git Workbench, MCP, Automations, Markdown & Mermaid/SVG Renderer, Security, Storage, Updater)
|   `-- KryonDesk.App/        (Avalonia 12 UI, Antigravity Dark OLED theme, ViewModels, Views, Controls, Services, Assets)
|-- tests/
|   `-- KryonDesk.Core.Tests/ (xUnit test suite)
|-- docs/
|   |-- assets/              (README SVG banners)
|   `-- screenshots/         (README hero & feature screenshots)
|-- scripts/                  (publish.ps1, generate-icon.ps1)
|-- .github/workflows/        (ci.yml, release.yml)
`-- build.bat
```

## Disclaimer

- **Unofficial Client & Non-Affiliation:** **KryonDesk** is an independent, unofficial third-party desktop client created by Aozora Kenzu / AKZ Team. It is **not affiliated with, endorsed, sponsored, or officially supported by** Google, Google Antigravity (`agy`), Google Workspace, GitHub, Microsoft, Cloudflare, OpenAI, Anthropic, OpenRouter, or any other AI or cloud provider integrated into this software.
- **Trademarks:** All product names, logos, and brands (including Google Antigravity, Google Gemini, Gmail, Google Drive, Google Docs, Google Sheets, GitHub, GitHub Copilot, Microsoft OneDrive, Cloudflare, OpenAI, Anthropic, Claude, OpenRouter, and Zed) belong to their respective owners and are referenced solely for identification and compatibility purposes.
- **BYOK, Multi-Account & Terms Compliance:** Users connect using their own accounts, OAuth sessions, Personal Access Tokens (PATs), API keys, or subscriptions, and remain solely responsible for adhering to each provider's Terms of Service, usage limits, and billing. Multi-account switching in **Settings → Accounts** is strictly manual—KryonDesk does **not** perform automatic account rotation or quota-limit bypass.
- **Security, Local Privacy & No Warranty:** KryonDesk runs locally without developer telemetry; API keys in `data/providers.json`, Copilot PATs in `data/accounts.json`, and Connector tokens/OAuth credentials in `data/connectors.json` are protected via Windows DPAPI (`CurrentUser`), while Antigravity CLI profiles are isolated per account under `data/accounts/agy/<id>/.gemini/`. Prompts and workspace context are sent directly to your chosen provider endpoints. This software is provided "as is" under the MIT License without warranty.

## Support KryonDesk

If KryonDesk helps your daily workflow, consider supporting its development (including future Windows code-signing certificate costs):

<p align="center">
  <a href="https://sociabuzz.com/akz_team/tribe" target="_blank" rel="noopener noreferrer">
    <img src="docs/assets/donate-sociabuzz.svg" alt="Support KryonDesk on SociaBuzz" width="268" height="48" />
  </a>
</p>

## Support & Links

- **Developer:** Aozora Kenzu
- **Organization:** AKZ Team
- **Email:** [aozora@botsec.dev](mailto:aozora@botsec.dev)
- **Website:** [https://akzhub.dev](https://akzhub.dev)
- **Telegram:** [@AozoraKZ](https://t.me/AozoraKZ)
- **Repository:** [https://github.com/aozora-kenzu/KryonDesk](https://github.com/aozora-kenzu/KryonDesk)

## License

MIT License — Copyright (c) 2026 Aozora Kenzu / AKZ Team. See [LICENSE](LICENSE).
