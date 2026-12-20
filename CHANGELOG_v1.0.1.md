# KryonDesk v1.0.1 — Release Notes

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
