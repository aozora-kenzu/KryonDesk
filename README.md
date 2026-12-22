<p align="center">
  <img src="src/KryonDesk.App/Assets/appicon.png" width="96" alt="KryonDesk Icon" />
</p>

<h1 align="center">KryonDesk v1 (v1.0.8)</h1>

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
  <a href="https://t.me/AozoraKZ"><img src="https://badges.botsec.dev/badge/Telegram-2CA5E0?logo=telegram&amp;logoColor=white" alt="Telegram" /></a>
  <a href="mailto:aozora@botsec.dev"><img src="https://badges.botsec.dev/badge/Email-D14836?logo=gmail&amp;logoColor=white" alt="Email" /></a>
  <a href="https://botsec.dev"><img src="https://badges.botsec.dev/badge/Website-58a6ff?logo=googlechrome&amp;logoColor=white" alt="Website" /></a>
</p>

<p align="center">
  <img src="docs/screenshots/hero-workspace.png" width="100%" alt="KryonDesk Active Agentic Workspace" />
</p>

## Overview

**KryonDesk** is a 100% portable single-file Windows desktop workspace that unifies multiple AI providers under an **Antigravity Dark (OLED)** interface using embedded `IoskeleyMono` typography and Hugeicons SVGs. It runs with zero Windows Registry writes, zero `%AppData%` pollution, and zero administrator elevation (`asInvoker`).

> [!IMPORTANT]
> **Unofficial Client Disclaimer:** **KryonDesk** is an independent, unofficial third-party desktop application developed by Aozora Kenzu / AKZ Team. It is **not affiliated with, endorsed, sponsored, or officially supported by** GitHub, Microsoft, OpenAI, Anthropic, Google, OpenRouter, or any other integrated service providers. All trademarks belong to their respective owners.

## Screenshots

| Home & Empty State | Multi-Provider Model Tree |
| :---: | :---: |
| ![Home & Empty State](docs/screenshots/home-empty.png) | ![Multi-Provider Model Tree](docs/screenshots/model-picker.png) |
| **Providers & API Configuration** | **About & Portable Updater** |
| ![Providers & API Configuration](docs/screenshots/settings-providers.png) | ![About & Portable Updater](docs/screenshots/about-updater.png) |

## Highlights

- **Multi-Provider Native Streaming:** OpenAI, OpenRouter, Anthropic Messages API, Google Gemini API, **GitHub Copilot CLI Portable (ACP via Fine-Grained PAT + Auto mode + live quota %)**, and unlimited custom OpenAI-compatible endpoints.
- **Floating Composer & Multimodal Vision:** Host (`This computer` / SSH), Project selector, Git branch & isolated worktree creator, `+ Add Context`, clipboard screenshot paste (`Ctrl+V`), drag-and-drop & picker image attachments (PNG/JPG/WebP/GIF/BMP) with thumbnails and lightbox preview, searchable collapsible Model Tree with automatic `Thinking effort` hover submenu, `Agent` / `Chat-only` mode toggle, Local Permissions (`Request Review`, `Auto`, `Turbo`), auto-list continuation (`Shift+Enter`), 60 FPS adaptive smooth streaming pacer with sticky auto-scroll, and accurate **Tiktoken (`o200k_base`)** context usage ring.
- **Interleaved Agentic Timeline & Diff Side Panel:** Chronological segments separating narration from collapsible `Worked for ...` blocks (`4m 5s` humanized durations, collapsed by default with dynamic chevrons), Antigravity-style file-type badges on step rows, minimalist `Thought process` toggle, calm Gemini-style orbiting dots loader, live action labels, inline tool approval cards, stable sticky auto-scroll with **Reverse Infinite Scroll + Sliding Window** in Chat (`VirtualizingStackPanel` virtualization across Review Diff and Live Logs), and a collapsible `N files changed +N -M` summary card (across all providers including GitHub Copilot CLI) opening **DiffPlex** word-level diffs + background **TextMateSharp** syntax highlighting in the resizable Side Panel (`Review Diff` / `Live Logs`).
- **Organized Sidebar & Productivity:** Resizable auto-fit sidebar, 3-level collapsible **Projects** tree (`Projects` → `This Computer` / `Clouds/SSH` → project folders → conversations) and pinnable **Conversations** root (all collapsed by default on startup), right-click **Rename Conversation**, instant **SQLite FTS5** search (`Ctrl+K`), **Open IDE** targeting **Zed IDE**, MCP plugin manager (Stdio & HTTP JSON-RPC), background Automations scheduler with **Cronos** 5-field cron expressions, slim 6px non-overlapping dark scrollbars, and native Windows toast notifications with custom sound.
- **Hardened Security, Resilience & Portability:** API keys & PATs encrypted with Windows DPAPI (`CurrentUser`), automatic secret redaction in live/file logs, **Polly** HTTP auto-retry (`408/429/5xx` + `Retry-After`), persistent **SSH.NET** SFTP/SSH sessions with strict host isolation (zero silent fallback to local disk), strict workspace path containment, regex backtracking timeouts, single-instance named Mutex guard, `ForceSmoothAnimations` override, and GitHub Releases auto-updater with `.sha256` verification and automatic `.bak` cleanup.

## Supported Capabilities

- OpenAI & OpenAI-compatible SSE streaming (`/chat/completions` + tool calls + usage)
- OpenRouter catalog & model sync with metadata-driven reasoning level detection
- Anthropic native SSE (`/v1/messages` + `thinking_delta` + `tool_use`)
- Gemini native SSE (`streamGenerateContent?alt=sse` + thought parts + `functionCall`)
- GitHub Copilot CLI portable ACP runtime (`data/bin/copilot.exe`) authenticated via Fine-Grained PAT with **Auto** mode (Copilot Free compatible) and automatic plan/quota detection (`Copilot Free`, `Pro`, `Pro+`, `Business`, `Enterprise`)
- Local or SSH built-in tools (`read_file`, `write_file`, `edit_file`, `list_directory`, `search_files`, `run_command`, `git_status`, `git_diff`) constrained to the active workspace root
- MCP plugin support (Stdio with async stderr draining + quoted args/env forwarding to Copilot ACP, and HTTP JSON-RPC 2.0)
- `@` file mentions and `/` slash commands (`/clear`, `/diff`, `/git`, `/usage`, `/settings`, `/review`, `/help`)
- Native CommonMark & GFM Markdown rendering powered by **Markdig** with incremental in-place streaming updates, **`AvaloniaEdit 12`** read-only code blocks (line numbers, `O(1)` incremental streaming append, smart `640px` height cap) and virtualized background **TextMateSharp** syntax highlighting (60+ languages), slim 6px non-overlapping horizontal scrollbars, GFM tables, and task lists
- Multimodal vision & screenshot paste (`Ctrl+V` / `Shift+Insert`, drag-and-drop, PNG/JPG/WebP/GIF/BMP with auto BMP-to-PNG conversion) stored portably in `data/attachments/` and sent via OpenAI `image_url`, Anthropic `image`, Gemini `inlineData`, and Copilot ACP `image` content blocks
- Turn-scoped workspace diff tracking (Git repos and non-Git folders) powered by **DiffPlex** with inline word-level emphasis and collapsible per-turn file change cards opening in a resizable `Review Diff` / `Live Logs` Side Panel
- **Polly** HTTP auto-retry with `Retry-After` handling, **Microsoft.ML.Tokenizers** (`o200k_base`) token counting, **Cronos** 5-field cron scheduling, persistent **SSH.NET** SFTP/SSH sessions, and **SQLite FTS5** instant conversation search (`data/search-index.db`)

## Portable Setup & Directory Layout

Download `KryonDesk.exe` (or extract `KryonDesk-v1.0.8-win-x64-portable.zip`) into any writable folder and run it directly:

```text
KryonDesk/
|-- KryonDesk.exe
`-- data/
    |-- settings.json
    |-- providers.json       (DPAPI-encrypted API keys & GitHub PATs)
    |-- projects.json
    |-- ssh-hosts.json
    |-- automations.json
    |-- plugins.json
    |-- usage.json
    |-- window-state.json
    |-- search-index.db      (SQLite FTS5 full-text search index)
    |-- attachments/         (portable pasted screenshots & attached images)
    |-- bin/                 (optional portable GitHub Copilot CLI binary)
    |-- copilot-home/        (isolated portable Copilot CLI home)
    |-- conversations/
    |-- logs/
    `-- updates/
```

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
|   |-- KryonDesk.Core/       (Providers, Copilot ACP/Quota, Agent, Git, MCP, Automations, Markdown, Security, Storage, Updater)
|   `-- KryonDesk.App/        (Avalonia 12 UI, Antigravity Dark OLED theme, ViewModels, Views, Controls, Services, Assets)
|-- tests/
|   `-- KryonDesk.Core.Tests/ (xUnit test suite)
|-- docs/
|   `-- screenshots/          (README hero & feature screenshots)
|-- scripts/                  (publish.ps1, generate-icon.ps1)
|-- .github/workflows/        (ci.yml, release.yml)
`-- build.bat
```

## Disclaimer

- **Unofficial Client & Non-Affiliation:** **KryonDesk** is an independent, unofficial third-party desktop client created by Aozora Kenzu / AKZ Team. It is **not affiliated with, endorsed, sponsored, or officially supported by** GitHub, Microsoft, OpenAI, Anthropic, Google, OpenRouter, or any other AI provider or tool integrated into this software.
- **Trademarks:** All product names, logos, and brands (including GitHub Copilot, OpenAI, Anthropic, Claude, Google Gemini, OpenRouter, and Zed) belong to their respective owners and are referenced solely for identification and compatibility purposes.
- **BYOK (Bring Your Own Key) & Account Compliance:** Users connect using their own API keys, Personal Access Tokens (PATs), or subscriptions, and remain solely responsible for adhering to each provider's Terms of Service, usage limits, and billing.
- **Security, Local Privacy & No Warranty:** KryonDesk runs locally without developer telemetry; credentials in `data/providers.json` are protected via Windows DPAPI (`CurrentUser`), while prompts and files are sent directly to your chosen provider endpoints. This software is provided "as is" under the MIT License without warranty.

## Support & Links

- **Developer:** Aozora Kenzu
- **Organization:** AKZ Team
- **Email:** [aozora@botsec.dev](mailto:aozora@botsec.dev)
- **Website:** [https://botsec.dev](https://botsec.dev)
- **Telegram:** [@AozoraKZ](https://t.me/AozoraKZ)
- **Repository:** [https://github.com/aozora-kenzu/KryonDesk](https://github.com/aozora-kenzu/KryonDesk)

## License

MIT License — Copyright (c) 2026 Aozora Kenzu / AKZ Team. See [LICENSE](LICENSE).
