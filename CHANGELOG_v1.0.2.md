# KryonDesk v1.0.2 — Release Notes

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
