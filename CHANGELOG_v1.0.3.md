# KryonDesk v1.0.3 — Release Notes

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
