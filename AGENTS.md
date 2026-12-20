# AGENTS.md — KryonDesk

Spesifikasi dan override lokal untuk project **KryonDesk**. File ini melengkapi aturan global dan **menimpa (override) Bagian 4 (Layout & Palet Warna)** agar sesuai gaya **Antigravity Dark (OLED)**.

## 1. Identitas Project
- **Nama Aplikasi:** `KryonDesk`
- **Repository:** `https://github.com/aozora-kenzu/KryonDesk`
- **Developer / Org:** `Aozora Kenzu` / `AKZ Team` (`aozora@botsec.dev`)
- **Lisensi:** MIT (`Copyright (c) 2026 Aozora Kenzu / AKZ Team`)
- **Domain:** Portable Windows AI multi-provider agentic workspace (`OpenAI`, `OpenRouter`, `Anthropic`, `Gemini`, `GitHub Models (PAT)`, `Custom OpenAI-Compatible API`) dengan tool calling lokal/SSH, Git branch/worktree, MCP plugins, dan automations.

## 2. Arsitektur & Stack (Ikut Standar Global)
- **Stack:** `.NET 10` + `Avalonia UI 12.2.1` + `CommunityToolkit.Mvvm 8.4.2` (tanpa WebView2/Electron/Tauri/Wails).
- **Portabilitas:** Single-file self-contained `win-x64` (`KryonDesk.exe`), seluruh state/config/log/secret di `<ExeDir>/data/`. Zero Registry, zero `%AppData%`, `level="asInvoker"`, named Mutex single-instance.
- **Font:** `IoskeleyMono` (`avares://KryonDesk/Assets/Fonts#Ioskeley Mono`) untuk **seluruh** UI, chat, kode, dan log.
- **Ikon:** Hugeicons SVG di `Assets/Icons/` (embedded `AvaloniaResource`, tanpa CDN, tanpa path lokal hardcoded).
- **Keamanan:** API key & GitHub PAT dienkripsi memakai Windows DPAPI (`CurrentUser`) + redaksi otomatis di seluruh log UI & file log.
- **Bahasa:** UI, log, kode, `README.md`, `CHANGELOG.md` → **Inggris**. Chat & komentar kode → **Indonesia**.
- **Struktur:** `src/KryonDesk.Core`, `src/KryonDesk.App`, `tests/KryonDesk.Core.Tests`, `scripts/`, `docs/screenshots/`, `.github/workflows/`, `build.bat`.

## 3. Override Bagian 4 — Tema & Layout Antigravity Dark (OLED)
Mengabaikan layout Zed.dev dan palet GitHub Dark global, KryonDesk menggunakan tema **Antigravity Dark (OLED)**:
- **Kanvas Utama:** `#000000` (pure black)
- **Sidebar:** `#0e0e10`
- **Floating Composer & Kartu:** `#141417`
- **Popover / Modal / Dropdown:** `#16161a`
- **Hover Surface:** `#1e1e24`
- **Border:** `#24242a` (redup), `#2f2f38` (utama)
- **Teks:** `#f3f4f6` (utama), `#9a9aa6` (sekunder), `#666672` (redup)
- **Aksen Semantik:**
  - Info / Primary: `#60a5fa` / `#3b82f6`
  - Sukses / Added (`+`): `#34d399`
  - Error / Removed (`-`) / Destruktif: `#f87171`
  - Peringatan: `#fbbf24`
  - Reasoning / MCP / Purple: `#a78bfa`
  - Primary CTA & Send button: `#2563eb` (hover `#3b82f6`) dengan teks/ikon `#ffffff` (tanpa tombol putih)
- **Layout:** Custom frameless titlebar, collapsible left sidebar (`+ New Conversation`, `Automations`, `Plugins`, `Projects` tree, `Settings`), center empty/chat canvas dengan floating rounded composer (Host, Project, Branch/Worktree, `+ Add Context`, Model/Provider, Local Permissions, Context Ring, Send/Stop), optional right drawer (`Diff Review` / `Live Logs`), in-app toast & custom dark modals (tanpa `MessageBox` OS).
- **Modal About:** Tetap memuat header ikon + nama + badge versi + tagline/stack, kartu *Application Update* (cek manual/otomatis GitHub Releases + `.sha256` + restart atomic tanpa hapus `data/`), tabel metadata kunci-nilai (termasuk `App Folder` & `Data Folder` runtime), dan tombol `GitHub Profile` / `Telegram`, dengan styling **Antigravity Dark (OLED)**.
- **Force Smooth Animations:** Pengaturan persisten `ForceSmoothAnimations` (default `true`) di Settings & About agar transisi/streaming tetap mulus meski Windows Animation effects mati.
