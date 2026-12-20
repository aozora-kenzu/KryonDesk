<p align="center">
  <img src="src/KryonDesk.App/Assets/appicon.png" width="96" alt="KryonDesk Icon" />
</p>

<h1 align="center">KryonDesk v1 (v1.0.1)</h1>

<p align="center">
  Portable Windows desktop multi-provider AI agentic workspace built with .NET 10, Avalonia UI 12, and CommunityToolkit.Mvvm.
</p>

<p align="center">
  <img src="https://badges.botsec.dev/badge/Version/v1.0.1/blue" alt="Version" />
  <img src="https://badges.botsec.dev/badge/Platform/Windows_x64/60a5fa" alt="Platform" />
  <img src="https://badges.botsec.dev/badge/Stack/.NET_10_+_Avalonia_12/a78bfa" alt="Stack" />
</p>
<p align="center">
  <img src="https://badges.botsec.dev/badge/Portable/Single_File_EXE/34d399" alt="Portable" />
  <img src="https://badges.botsec.dev/badge/Security/DPAPI_Encrypted/fbbf24" alt="Security" />
  <img src="https://badges.botsec.dev/badge/License/MIT/9a9aa6" alt="License" />
</p>
<p align="center">
  <img src="https://badges.botsec.dev/badge/Providers/OpenAI_OpenRouter_Anthropic_Gemini_GitHub_Copilot_Custom/3b82f6" alt="Providers" />
</p>

<p align="center">
  <img src="docs/screenshots/hero-workspace.png" width="100%" alt="KryonDesk Active Agentic Workspace" />
</p>

## Overview

**KryonDesk** is a 100% portable single-file Windows desktop workspace that unifies multiple AI providers under an **Antigravity Dark (OLED)** interface using embedded `IoskeleyMono` typography and Hugeicons SVGs. It runs with zero Windows Registry writes, zero `%AppData%` pollution, and zero administrator elevation (`asInvoker`).

## Screenshots

| Home & Empty State | Multi-Provider Model Tree |
| :---: | :---: |
| ![Home & Empty State](docs/screenshots/home-empty.png) | ![Multi-Provider Model Tree](docs/screenshots/model-picker.png) |
| **Providers & API Configuration** | **About & Portable Updater** |
| ![Providers & API Configuration](docs/screenshots/settings-providers.png) | ![About & Portable Updater](docs/screenshots/about-updater.png) |

## Highlights

- **Multi-Provider Native Streaming:** OpenAI, OpenRouter, Anthropic Messages API, Google Gemini API, **GitHub Copilot CLI Portable (ACP via Fine-Grained PAT + Auto mode + live quota %)**, and unlimited custom OpenAI-compatible endpoints.
- **Floating Composer & Context Controls:** Host (`This computer` / SSH), Project selector, Git branch & isolated worktree creator, `+ Add Context`, searchable collapsible Model Tree with automatic `Thinking effort` hover submenu, `Agent` / `Chat-only` mode toggle, Local Permissions (`Request Review`, `Auto`, `Turbo`), auto-list continuation (`Shift+Enter`), and context usage ring.
- **Interleaved Agentic Timeline:** Chronological segments separating narration from collapsible `Worked for ...` blocks (collapsed by default with dynamic chevrons), calm Gemini-style orbiting dots loader, live action labels (`Finding`, `Viewing`, `Searching`, `Editing`, `Checking`, `Running`), human-readable step details with live tool outputs, inline tool approval cards, and unified Diff Review drawer.
- **Organized Sidebar & Productivity:** Resizable auto-fit sidebar, collapsible & pinnable **Projects** and **Conversations** roots (collapsed by default on startup), right-click **Rename Conversation**, quick search (`Ctrl+K`), **Open IDE** targeting **Zed IDE**, MCP plugin manager (Stdio & HTTP JSON-RPC), background Automations scheduler, and native Windows toast notifications with custom sound.
- **Hardened Security & Portability:** API keys & PATs encrypted with Windows DPAPI (`CurrentUser`), automatic secret redaction in live/file logs, strict workspace path containment for built-in tools, regex backtracking timeouts, quoted SSH `ArgumentList` execution, single-instance named Mutex guard, `ForceSmoothAnimations` override, and GitHub Releases auto-updater requiring verified `.sha256` checksums.

## Supported Capabilities

- OpenAI & OpenAI-compatible SSE streaming (`/chat/completions` + tool calls + usage)
- OpenRouter catalog & model sync with metadata-driven reasoning level detection
- Anthropic native SSE (`/v1/messages` + `thinking_delta` + `tool_use`)
- Gemini native SSE (`streamGenerateContent?alt=sse` + thought parts + `functionCall`)
- GitHub Copilot CLI portable ACP runtime (`data/bin/copilot.exe`) authenticated via Fine-Grained PAT with **Auto** mode (Copilot Free compatible) and automatic plan/quota detection (`Copilot Free`, `Pro`, `Pro+`, `Business`, `Enterprise`)
- Local or SSH built-in tools (`read_file`, `write_file`, `edit_file`, `list_directory`, `search_files`, `run_command`, `git_status`, `git_diff`) constrained to the active workspace root
- MCP plugin support (Stdio with async stderr draining + quoted args/env forwarding to Copilot ACP, and HTTP JSON-RPC 2.0)
- `@` file mentions and `/` slash commands (`/clear`, `/diff`, `/git`, `/usage`, `/settings`, `/review`, `/help`)
- Native CommonMark & GFM Markdown rendering powered by Markdig (nested inline formatting, GFM tables with horizontal scrolling, task lists, and fenced code blocks)

## Portable Setup & Directory Layout

Download `KryonDesk.exe` (or extract `KryonDesk-v1.0.1-win-x64-portable.zip`) into any writable folder and run it directly:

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

## Support & Links

- **Developer:** Aozora Kenzu
- **Organization:** AKZ Team
- **Email:** [aozora@botsec.dev](mailto:aozora@botsec.dev)
- **Website:** [https://botsec.dev](https://botsec.dev)
- **Telegram:** [@AozoraKZ](https://t.me/AozoraKZ)
- **Repository:** [https://github.com/aozora-kenzu/KryonDesk](https://github.com/aozora-kenzu/KryonDesk)

## License

MIT License — Copyright (c) 2026 Aozora Kenzu / AKZ Team. See [LICENSE](LICENSE).
